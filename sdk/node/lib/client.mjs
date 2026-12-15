import { spawn as nodeSpawn } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { EventEmitter } from 'node:events';
import { join, resolve } from 'node:path';
import { StringDecoder } from 'node:string_decoder';

export const PROTOCOL_VERSION = 1;
const DEFAULT_MAX_RESPONSE_BYTES = 4 * 1024 * 1024;
const MAX_UNSETTLED_REQUESTS = 4096;
const MAX_STDERR_LINE_CHARS = 16 * 1024;

export class ComToolTransportError extends Error {
  constructor(kind, message, {
    classification = 'transport_failure',
    submitted = false,
    requestId = null,
    operation = null,
    cause,
    details
  } = {}) {
    super(message, cause === undefined ? undefined : { cause });
    this.name = 'ComToolTransportError';
    this.kind = kind;
    this.classification = classification;
    this.submitted = submitted;
    this.requestId = requestId;
    this.operation = operation;
    this.details = details ?? null;
  }
}

export function createRequestId(prefix = 'node') {
  const safePrefix = String(prefix)
    .replace(/[^A-Za-z0-9_.-]/g, '-')
    .slice(0, 24) || 'node';
  return `${safePrefix}-${randomUUID()}`;
}

export function resolveDefaultCliPath(env = process.env) {
  if (env.COMTOOL_V2_CLI_PATH) {
    return resolve(env.COMTOOL_V2_CLI_PATH);
  }

  if (!env.LOCALAPPDATA) {
    throw new ComToolTransportError(
      'cli_path_unavailable',
      'COM Tool V2 CLI path could not be inferred because LOCALAPPDATA is unset. Set COMTOOL_V2_CLI_PATH or pass cliPath.',
      { classification: 'transport_not_started' }
    );
  }

  return join(
    env.LOCALAPPDATA,
    'Programs',
    'ComToolV2',
    'current',
    'ComTool.Cli.exe'
  );
}

export function unwrapProtocolValue(protocolValue) {
  if (protocolValue == null || typeof protocolValue !== 'object') {
    return undefined;
  }
  return protocolValue.value;
}

export class ComToolClient extends EventEmitter {
  #command;
  #args;
  #cwd;
  #env;
  #spawn;
  #maxResponseBytes;
  #selfHeal;
  #child = null;
  #startPromise = null;
  #healingPromise = null;
  #closing = false;
  #faulted = false;
  #pending = new Map();
  // Timed-out/aborted submitted IDs remain reserved until their response is
  // drained or this child generation is retired. Never match a late reply to
  // a different invocation with the same ID.
  #abandoned = new Map();
  #stdoutDecoder = new StringDecoder('utf8');
  #stderrDecoder = new StringDecoder('utf8');
  #stdoutBuffer = '';
  #stderrBuffer = '';
  #stderrDiscarding = false;

  constructor({
    cliPath,
    pipeName,
    cwd,
    env = process.env,
    spawnImpl = nodeSpawn,
    maxResponseBytes = DEFAULT_MAX_RESPONSE_BYTES,
    selfHeal = true,
    transportCommand
  } = {}) {
    super();

    if (!Number.isSafeInteger(maxResponseBytes) || maxResponseBytes < 1024) {
      throw new TypeError('maxResponseBytes must be an integer >= 1024.');
    }
    if (typeof selfHeal !== 'boolean') {
      throw new TypeError('selfHeal must be a boolean.');
    }

    this.#cwd = cwd;
    this.#env = env;
    this.#spawn = spawnImpl;
    this.#maxResponseBytes = maxResponseBytes;
    this.#selfHeal = selfHeal;

    if (transportCommand !== undefined) {
      if (
        transportCommand == null ||
        typeof transportCommand.command !== 'string' ||
        transportCommand.command.length === 0 ||
        !Array.isArray(transportCommand.args)
      ) {
        throw new TypeError(
          'transportCommand must be { command: string, args: string[] }.'
        );
      }
      this.#command = transportCommand.command;
      this.#args = [...transportCommand.args];
    } else {
      this.#command = cliPath
        ? resolve(cliPath)
        : resolveDefaultCliPath(env);
      this.#args = ['stdio'];
      if (pipeName) {
        this.#args.push('--pipe', String(pipeName));
      }
      if (!selfHeal) {
        this.#args.push('--no-self-heal');
      }
    }
  }

  get started() {
    return this.#child !== null && !this.#faulted && !this.#closing;
  }

  async start() {
    if (this.#closing) {
      throw new ComToolTransportError(
        'client_closed',
        'COM Tool client has already been closed.',
        { classification: 'transport_not_started' }
      );
    }

    if (this.#startPromise) return this.#startPromise;

    this.#startPromise = new Promise((resolveStart, rejectStart) => {
      let child;
      try {
        child = this.#spawn(this.#command, this.#args, {
          cwd: this.#cwd,
          env: this.#env,
          shell: false,
          windowsHide: true,
          stdio: ['pipe', 'pipe', 'pipe']
        });
      } catch (error) {
        rejectStart(new ComToolTransportError(
          'transport_spawn_failed',
          `Failed to start COM Tool stdio transport: ${error.message}`,
          {
            classification: 'transport_not_started',
            submitted: false,
            cause: error
          }
        ));
        return;
      }

      this.#child = child;

      child.stdout.on('data', chunk => {
        if (child === this.#child) this.#onStdout(chunk);
      });
      child.stderr.on('data', chunk => {
        if (child === this.#child) this.#onStderr(chunk);
      });
      child.on('exit', (code, signal) =>
        this.#onExit(child, code, signal));
      child.on('error', error => this.#onChildError(child, error));
      // ChildProcess errors do not cover the three independent stdio streams.
      // In particular EPIPE on stdin must never become an uncaught exception.
      for (const stream of [child.stdin, child.stdout, child.stderr]) {
        stream.on('error', error => this.#onChildError(child, error));
      }

      child.once('spawn', () => {
        this.#emitEvent('transport.started', {
          command: this.#command,
          pid: child.pid ?? null
        });
        resolveStart(this);
      });

      child.once('error', error => {
        if (!child.pid) {
          rejectStart(new ComToolTransportError(
            'transport_spawn_failed',
            `Failed to start COM Tool stdio transport: ${error.message}`,
            {
              classification: 'transport_not_started',
              submitted: false,
              cause: error
            }
          ));
        }
      });
    });

    try {
      return await this.#startPromise;
    } catch (error) {
      this.#startPromise = null;
      throw error;
    }
  }

  async execute(operation, input = null, {
    id = createRequestId('op'),
    target,
    policy,
    preconditions,
    postconditions,
    signal,
    responseTimeoutMs
  } = {}) {
    if (typeof operation !== 'string' || operation.length === 0) {
      throw new TypeError('operation must be a non-empty string.');
    }

    const request = {
      protocolVersion: PROTOCOL_VERSION,
      id,
      operation,
      input
    };

    if (target !== undefined) request.target = target;
    if (policy !== undefined) request.policy = policy;
    if (preconditions !== undefined) request.preconditions = preconditions;
    if (postconditions !== undefined) request.postconditions = postconditions;

    return this.request(request, {
      signal,
      responseTimeoutMs
    });
  }

  async request(request, {
    signal,
    responseTimeoutMs
  } = {}) {
    // Own the envelope before the first await; caller changes must not alter
    // the on-wire identity or the correlation key after admission.
    if (request == null || typeof request !== 'object' || Array.isArray(request)) {
      throw new TypeError('request must be a protocol-v1 OperationRequest object.');
    }
    request = { ...request };
    if (
      typeof request.toJSON === 'function' ||
      request.protocolVersion !== PROTOCOL_VERSION ||
      typeof request.id !== 'string' ||
      request.id.length === 0 ||
      request.id.length > 128 ||
      typeof request.operation !== 'string' ||
      request.operation.length === 0
    ) {
      throw new TypeError(
        'request must be a valid protocol-v1 OperationRequest with id and operation.'
      );
    }

    validateAbortSignal(signal);
    const normalizedResponseTimeoutMs =
      validateResponseTimeoutMs(responseTimeoutMs);

    if (signal?.aborted) {
      throw new ComToolTransportError(
        'request_aborted',
        'COM Tool request was aborted before submission.',
        {
          classification: 'transport_not_sent',
          submitted: false,
          requestId: request.id,
          operation: request.operation
        }
      );
    }

    const targetId = request.target?.id ?? null;
    let frame;
    try {
      frame = JSON.stringify(request) + '\n';
    } catch (error) {
      throw new TypeError(
        `OperationRequest is not JSON-serializable: ${error.message}`
      );
    }

    const frameBytes = Buffer.byteLength(frame);
    if (frameBytes > 1024 * 1024) {
      throw new ComToolTransportError(
        'request_frame_too_large',
        `OperationRequest frame is ${frameBytes} bytes; V2 stdio accepts at most 1048576 bytes.`,
        { classification: 'transport_not_sent', submitted: false,
          requestId: request.id, operation: request.operation }
      );
    }

    await this.#ensureTransportAvailable(request);

    if (this.#closing || this.#faulted || !this.#child?.stdin?.writable) {
      throw this.#transportUnavailable(request);
    }

    if (this.#abandoned.has(request.id)) {
      throw new ComToolTransportError(
        'request_id_unsettled',
        `Request '${request.id}' has an unobserved response on this transport; reconcile it instead of reusing its ID.`,
        { classification: 'transport_not_sent', submitted: false, requestId: request.id, operation: request.operation }
      );
    }

    if (this.#pending.has(request.id)) {
      throw new Error(
        `A request with id '${request.id}' is already in flight on this client.`
      );
    }

    if (this.#pending.size + this.#abandoned.size >= MAX_UNSETTLED_REQUESTS) {
      throw new ComToolTransportError(
        'transport_request_limit',
        'COM Tool transport has reached its unsettled request limit.',
        { classification: 'transport_not_sent', submitted: false, requestId: request.id, operation: request.operation }
      );
    }

    return new Promise((resolveRequest, rejectRequest) => {
      let responseTimer = null;
      let abortHandler = null;

      const cleanup = () => {
        if (responseTimer !== null) {
          clearTimeout(responseTimer);
          responseTimer = null;
        }
        if (abortHandler !== null && signal) {
          signal.removeEventListener('abort', abortHandler);
          abortHandler = null;
        }
      };

      const pending = {
        requestId: request.id,
        operation: request.operation,
        submitted: false,
        resolve(value) {
          cleanup();
          resolveRequest(value);
        },
        reject(error) {
          cleanup();
          rejectRequest(error);
        }
      };
      this.#pending.set(request.id, pending);

      const stopWaiting = (kind, message) => {
        if (this.#pending.get(request.id) !== pending) return;
        this.#pending.delete(request.id);
        if (pending.submitted) this.#abandoned.set(request.id, pending.operation);
        pending.reject(new ComToolTransportError(
          kind,
          message,
          {
            classification: pending.submitted
              ? 'transport_ambiguous'
              : 'transport_not_sent',
            submitted: pending.submitted,
            requestId: request.id,
            operation: request.operation
          }
        ));
      };

      if (signal) {
        abortHandler = () => stopWaiting(
          'request_aborted',
          pending.submitted
            ? 'COM Tool caller stopped waiting after request submission; execution outcome is unknown.'
            : 'COM Tool request was aborted before submission.'
        );
        signal.addEventListener('abort', abortHandler, { once: true });
        if (signal.aborted) {
          abortHandler();
          return;
        }
      }

      if (normalizedResponseTimeoutMs !== null) {
        responseTimer = setTimeout(() => stopWaiting(
          'response_wait_timeout',
          pending.submitted
            ? `COM Tool response was not observed within ${normalizedResponseTimeoutMs} ms after submission; execution outcome is unknown.`
            : `COM Tool request could not be submitted within ${normalizedResponseTimeoutMs} ms.`
        ), normalizedResponseTimeoutMs);
        responseTimer.unref?.();
      }

      const child = this.#child;
      // A write invocation can transfer bytes before surfacing an error. Once
      // it is attempted, neither a callback nor a thrown error proves non-delivery.
      pending.submitted = true;
      try {
        child.stdin.write(frame, 'utf8', error => {
          // A delayed callback from a retired child must not affect its successor.
          if (!error || child !== this.#child) return;
          this.#fault(new ComToolTransportError(
            'transport_write_failed',
            `COM Tool transport write failed: ${error.message}`,
            { classification: 'transport_ambiguous', submitted: true, cause: error }
          ));
        });
      } catch (error) {
        this.#fault(new ComToolTransportError(
          'transport_write_failed',
          `COM Tool transport write failed: ${error.message}`,
          { classification: 'transport_ambiguous', submitted: true, cause: error }
        ));
        return;
      }
      this.#emitEvent('request.submitted', {
        id: request.id,
        operation: request.operation,
        targetId
      });
    });
  }

  async #ensureTransportAvailable(request) {
    if (this.#closing) throw this.#transportUnavailable(request);
    if (this.#faulted || (this.#child && !this.#child.stdin?.writable)) {
      if (!this.#selfHeal) {
        throw this.#transportUnavailable(request);
      }
      await this.#healTransport('faulted_or_unwritable');
    }

    await this.start();

    if (this.#faulted || !this.#child?.stdin?.writable) {
      if (!this.#selfHeal) {
        throw this.#transportUnavailable(request);
      }

      // One bounded repair attempt for this not-yet-submitted request. If the
      // replacement also dies immediately, surface a normal transport-not-sent
      // error rather than looping or changing request identity.
      await this.#healTransport('unavailable_after_start');
    }

    if (this.#faulted || !this.#child?.stdin?.writable) {
      throw this.#transportUnavailable(request);
    }
  }

  async #healTransport(reason) {
    if (this.#healingPromise) {
      return this.#healingPromise;
    }
    if (this.#pending.size !== 0) {
      throw new ComToolTransportError(
        'transport_self_heal_blocked',
        'COM Tool transport cannot self-heal while requests are still in flight.',
        {
          classification: 'transport_not_sent',
          submitted: false,
          details: { pending: this.#pending.size, reason }
        }
      );
    }

    const previous = this.#child;
    this.#healingPromise = (async () => {
      this.#emitEvent('transport.self_heal.started', {
        reason,
        previousPid: previous?.pid ?? null
      });

      if (
        previous &&
        previous.exitCode === null &&
        previous.signalCode === null
      ) {
        try {
          previous.kill();
        } catch {
          // Best effort. Stale-child callbacks are identity-filtered below.
        }
      }

      if (this.#child === previous) {
        this.#child = null;
      }
      this.#startPromise = null;
      this.#abandoned.clear();
      this.#faulted = false;
      this.#stdoutDecoder = new StringDecoder('utf8');
      this.#stderrDecoder = new StringDecoder('utf8');
      this.#stdoutBuffer = '';
      this.#stderrBuffer = '';
      this.#stderrDiscarding = false;

      try {
        await this.start();
        if (this.#faulted || !this.#child?.stdin?.writable) {
          throw new ComToolTransportError(
            'transport_self_heal_failed',
            'COM Tool replacement stdio transport is not writable.',
            {
              classification: 'transport_not_started',
              submitted: false,
              details: { reason }
            }
          );
        }

        this.#emitEvent('transport.self_heal.completed', {
          reason,
          pid: this.#child?.pid ?? null
        });
      } catch (error) {
        this.#emitEvent('transport.self_heal.failed', {
          reason,
          message: error?.message ?? String(error)
        });
        throw error;
      } finally {
        this.#healingPromise = null;
      }
    })();

    return this.#healingPromise;
  }

  #transportUnavailable(request) {
    return new ComToolTransportError(
      'transport_unavailable',
      this.#selfHeal
        ? 'COM Tool stdio transport is not writable after self-healing.'
        : 'COM Tool stdio transport is not writable and self-healing is disabled.',
      {
        classification: 'transport_not_sent',
        submitted: false,
        requestId: request?.id ?? null,
        operation: request?.operation ?? null
      }
    );
  }

  async close({
    killAfterMs = 2000,
    forceKillWaitMs = 2000
  } = {}) {
    if (this.#closing) return;
    this.#closing = true;

    const child = this.#child;
    if (!child) return;

    if (child.stdin.writable) {
      child.stdin.end();
    }

    if (child.exitCode !== null || child.signalCode !== null) {
      return;
    }

    await new Promise(resolveClose => {
      let done = false;
      let forceWaitTimer = null;

      const finish = () => {
        if (done) return;
        done = true;
        clearTimeout(graceTimer);
        if (forceWaitTimer) clearTimeout(forceWaitTimer);
        resolveClose();
      };

      const graceTimer = setTimeout(() => {
        try {
          child.kill();
        } catch {
          // Best effort process teardown only.
        }

        // Do not report "closed" merely because termination was requested.
        // Wait for the owned transport process to actually exit, bounded so a
        // broken child cannot hang caller shutdown forever.
        forceWaitTimer = setTimeout(() => {
          try {
            child.kill();
          } catch {
            // Final best-effort termination only.
          }
          finish();
        }, forceKillWaitMs);
        forceWaitTimer.unref?.();
      }, killAfterMs);

      graceTimer.unref?.();
      child.once('exit', finish);
    });
  }

  #onStdout(chunk) {
    this.#stdoutBuffer += this.#stdoutDecoder.write(chunk);

    while (true) {
      const newline = this.#stdoutBuffer.indexOf('\n');
      if (newline < 0) break;
      const line = this.#stdoutBuffer.slice(0, newline).replace(/\r$/, '');
      this.#stdoutBuffer = this.#stdoutBuffer.slice(newline + 1);
      if (line.length === 0) continue;

      if (Buffer.byteLength(line) > this.#maxResponseBytes) {
        this.#fault(
          new ComToolTransportError(
            'transport_response_too_large',
            `COM Tool stdio response exceeded ${this.#maxResponseBytes} bytes.`,
            {
              classification: 'transport_ambiguous',
              submitted: true
            }
          )
        );
        return;
      }

      this.#handleResponseLine(line);
      if (this.#faulted) return;
    }

    if (Buffer.byteLength(this.#stdoutBuffer) > this.#maxResponseBytes) {
      this.#fault(
        new ComToolTransportError(
          'transport_response_too_large',
          `COM Tool stdio response exceeded ${this.#maxResponseBytes} bytes.`,
          {
            classification: 'transport_ambiguous',
            submitted: true
          }
        )
      );
    }
  }

  #handleResponseLine(line) {
    let response;
    try {
      response = JSON.parse(line);
    } catch (error) {
      this.#fault(new ComToolTransportError(
        'transport_invalid_json',
        'COM Tool stdio returned invalid JSON.',
        {
          classification: 'transport_ambiguous',
          submitted: true,
          cause: error,
          details: { line: line.slice(0, 4096) }
        }
      ));
      return;
    }

    const id = response?.id;
    if (typeof id !== 'string') {
      this.#fault(new ComToolTransportError(
        'transport_response_missing_id',
        'COM Tool stdio returned a response without a request id.',
        {
          classification: 'transport_ambiguous',
          submitted: true,
          details: { response }
        }
      ));
      return;
    }

    const pending = this.#pending.get(id);
    if (!pending) {
      const abandonedOperation = this.#abandoned.get(id);
      if (abandonedOperation !== undefined &&
          (response.protocolVersion !== PROTOCOL_VERSION ||
           response.operation !== abandonedOperation ||
           typeof response.ok !== 'boolean')) {
        this.#fault(new ComToolTransportError(
          'transport_response_mismatch',
          'COM Tool stdio returned mismatched metadata for an abandoned request.',
          { classification: 'transport_ambiguous', submitted: true, details: { id } }
        ));
        return;
      }
      this.#abandoned.delete(id);
      this.#emitEvent('response.orphaned', {
        id,
        operation: response?.operation ?? null
      });
      return;
    }

    if (response.protocolVersion !== PROTOCOL_VERSION ||
        response.operation !== pending.operation || typeof response.ok !== 'boolean') {
      this.#fault(new ComToolTransportError(
        'transport_response_mismatch',
        'COM Tool stdio returned a response with mismatched protocol or operation metadata.',
        { classification: 'transport_ambiguous', submitted: true, details: { id } }
      ));
      return;
    }

    this.#pending.delete(id);
    pending.resolve(response);
    this.#emitEvent('response.received', {
      id,
      operation: response?.operation ?? pending.operation,
      ok: response?.ok === true,
      status: response?.status ?? null,
      execution: response?.error?.execution ?? null
    });
  }

  #onStderr(chunk) {
    const decoded = this.#stderrDecoder.write(chunk);
    let start = 0;
    while (start < decoded.length) {
      const newline = decoded.indexOf('\n', start);
      const end = newline < 0 ? decoded.length : newline;
      if (!this.#stderrDiscarding) {
        const available = MAX_STDERR_LINE_CHARS - this.#stderrBuffer.length;
        const length = end - start;
        this.#stderrBuffer += decoded.slice(start, start + Math.min(available, length));
        if (length > available) {
          this.#emitEvent('transport.stderr', {
            message: this.#stderrBuffer,
            truncated: true
          });
          this.#stderrBuffer = '';
          this.#stderrDiscarding = true;
        }
      }
      if (newline < 0) break;
      if (!this.#stderrDiscarding) {
        const line = this.#stderrBuffer.replace(/\r$/, '');
        if (line.length > 0) this.#emitEvent('transport.stderr', { message: line });
      }
      this.#stderrBuffer = '';
      this.#stderrDiscarding = false;
      start = newline + 1;
    }
  }

  #onChildError(child, error) {
    if (child !== this.#child) return;
    this.#fault(new ComToolTransportError(
      'transport_process_error',
      `COM Tool stdio process failed: ${error.message}`,
      {
        classification: 'transport_ambiguous',
        submitted: true,
        cause: error
      }
    ));
  }

  #onExit(child, code, signal) {
    if (child !== this.#child) {
      this.#emitEvent('transport.stale_child_exited', {
        code,
        signal,
        pid: child?.pid ?? null
      });
      return;
    }

    if (this.#stderrBuffer.length > 0) {
      this.#emitEvent('transport.stderr', {
        message: this.#stderrBuffer
      });
      this.#stderrBuffer = '';
    }

    this.#emitEvent('transport.exited', {
      code,
      signal,
      expected: this.#closing
    });

    const error = new ComToolTransportError(
      'transport_exited',
      `COM Tool stdio transport exited${code === null ? '' : ` with code ${code}`}${signal ? ` (signal ${signal})` : ''}.`,
      {
        classification: 'transport_ambiguous',
        submitted: true,
        details: { code, signal, expected: this.#closing }
      }
    );
    this.#fault(error, { terminateChild: false });
  }

  #fault(error, { terminateChild = true } = {}) {
    if (this.#faulted) return;
    this.#faulted = true;

    if (terminateChild && this.#child) {
      try {
        this.#child.kill();
      } catch {
        // Best effort only.
      }
    }

    for (const [id, pending] of this.#pending) {
      this.#pending.delete(id);
      pending.reject(new ComToolTransportError(
        error.kind,
        error.message,
        {
          classification: pending.submitted
            ? 'transport_ambiguous'
            : 'transport_not_sent',
          submitted: pending.submitted,
          requestId: pending.requestId,
          operation: pending.operation,
          cause: error.cause,
          details: error.details
        }
      ));
    }
  }

  #emitEvent(event, fields = {}) {
    const diagnostic = { timestamp: new Date().toISOString(), event, ...fields };
    // Diagnostic observers are not part of the request state machine.
    // A thrown observer must not change a submitted mutation into a rejected
    // Promise, interrupt response parsing, or block transport startup.
    for (const listener of this.rawListeners('event')) {
      try {
        const returned = Reflect.apply(listener, this, [diagnostic]);
        if (returned != null && typeof returned.then === 'function') {
          Promise.resolve(returned).catch(() => {});
        }
      } catch {
        // A caller-owned observer cannot veto protocol progress.
      }
    }
  }
}

function validateAbortSignal(signal) {
  if (signal === undefined) return;
  if (
    signal == null ||
    typeof signal.aborted !== 'boolean' ||
    typeof signal.addEventListener !== 'function' ||
    typeof signal.removeEventListener !== 'function'
  ) {
    throw new TypeError('signal must be an AbortSignal-compatible object.');
  }
}

function validateResponseTimeoutMs(value) {
  if (value === undefined || value === null) return null;
  if (
    !Number.isSafeInteger(value) ||
    value < 1 ||
    value > 2_147_483_647
  ) {
    throw new RangeError(
      'responseTimeoutMs must be an integer between 1 and 2147483647 ms.'
    );
  }
  return value;
}

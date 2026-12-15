import {
  createRequestId,
  unwrapProtocolValue
} from './client.mjs';

export class ComToolTargetSession {
  #runner;
  #target;
  #leaseId;
  #leaseTransition = false;
  #leaseUsers = 0;
  #refreshSequence = 0;
  #appliedRefreshSequence = 0;

  constructor(runner, target, { leaseId = null } = {}) {
    if (
      runner == null ||
      typeof runner !== 'object' ||
      typeof runner.client?.execute !== 'function'
    ) {
      throw new TypeError('runner must be a ComToolRunner-like object.');
    }

    validateTarget(target);
    validateOptionalLeaseId(leaseId);

    this.#runner = runner;
    this.#target = structuredClone(target);
    this.#leaseId = leaseId ?? null;
  }

  get target() {
    return structuredClone(this.#target);
  }

  get identity() {
    return structuredClone(this.#target.identity ?? null);
  }

  get leaseId() {
    return this.#leaseId;
  }

  get leaseBusy() {
    return this.#leaseTransition || this.#leaseUsers !== 0;
  }

  bindLease(leaseId) {
    this.#ensureLeaseIdle();
    validateLeaseId(leaseId);
    if (this.#leaseId !== null && this.#leaseId !== leaseId) {
      throw new Error('Unbind or release the current lease before binding another.');
    }
    this.#leaseId = leaseId;
    return this;
  }

  unbindLease() {
    this.#ensureLeaseIdle();
    this.#leaseId = null;
    return this;
  }

  async refreshTarget({ refresh = true } = {}) {
    const sequence = ++this.#refreshSequence;
    const targets = await this.#runner.listTargets({ refresh });
    const current = targets.find(entry =>
      entry?.running === true &&
      entry?.target?.host === this.#target.target.host &&
      entry?.target?.id === this.#target.target.id
    );

    if (!current) {
      throw new Error(
        `Strong target '${this.#target.target.id}' is no longer running or discoverable.`
      );
    }

    validateTarget(current);
    if (
      current.identity.processId !== this.#target.identity.processId ||
      current.identity.processStartedAt !== this.#target.identity.processStartedAt
    ) {
      throw new Error(
        'Target identity changed while retaining the same target id; refusing silent generation substitution.'
      );
    }

    if (sequence > this.#appliedRefreshSequence) {
      this.#target = structuredClone(current);
      this.#appliedRefreshSequence = sequence;
    }
    return this.target;
  }

  async acquireLease(options = {}) {
    if (this.#leaseId !== null) {
      throw new Error(
        'Target session already has a bound lease; release or unbind it before acquiring another.'
      );
    }

    return this.#transitionLease(async () => {
      const lease = await this.#runner.acquireLease(this.target, options);
      validateLeaseId(lease.id);
      this.#leaseId = lease.id;
      return lease;
    });
  }

  async renewLease(options = {}) {
    const leaseId = this.#requireLease();
    return this.#transitionLease(async () => {
      const result = await this.#runner.renewLease(this.target, leaseId, options);
      if (result.id !== leaseId) throw new Error('Lease renewal returned a different lease identity.');
      return result;
    });
  }

  async releaseLease() {
    const leaseId = this.#requireLease();
    return this.#transitionLease(async () => {
      const result = await this.#runner.releaseLease(this.target, leaseId);
      if (result?.ok === true) this.#leaseId = null;
      return result;
    });
  }

  async execute(
    operation,
    input = null,
    {
      id = createRequestId('session'),
      policy,
      preconditions,
      postconditions,
      signal,
      responseTimeoutMs,
      useLease = true
    } = {}
  ) {
    if (typeof useLease !== 'boolean') throw new TypeError('useLease must be a boolean.');
    if (useLease) this.#ensureLeaseStable();
    if (!useLease && policy?.leaseId !== undefined) {
      throw new TypeError('useLease: false cannot be combined with policy.leaseId.');
    }
    const mergedPolicy = mergePolicy(policy, useLease ? this.#leaseId : null);
    const dispatch = () => this.#runner.client.execute(operation, input, {
      id,
      target: { ...this.#target.target },
      policy: mergedPolicy,
      preconditions,
      postconditions,
      signal,
      responseTimeoutMs
    });
    return mergedPolicy?.leaseId !== undefined
      ? this.#usingLease(dispatch)
      : dispatch();
  }

  async reconcile(options = {}) {
    this.#requireLease();
    return this.execute(
      'core.target.reconcile',
      {},
      { ...options, useLease: true }
    );
  }

  async reconcileMutation({
    incidentRequestId,
    expectedRevision,
    postconditions,
    ...options
  } = {}) {
    this.#requireLease();
    validateIncidentRequestId(incidentRequestId);
    validateExpectedRevision(expectedRevision);
    if (!Array.isArray(postconditions) || postconditions.length === 0) {
      throw new TypeError(
        'postconditions must be the non-empty exact original postcondition array.'
      );
    }

    return this.execute(
      'core.target.mutation.reconcile',
      { incidentRequestId, expectedRevision },
      {
        ...options,
        postconditions,
        useLease: true
      }
    );
  }

  async resolveIncident({
    incidentRequestId,
    expectedRevision,
    resolution,
    rationale,
    evidence,
    ...options
  } = {}) {
    this.#requireLease();
    validateIncidentRequestId(incidentRequestId);
    validateExpectedRevision(expectedRevision);
    if (resolution !== 'known_changed' && resolution !== 'known_unchanged') {
      throw new TypeError(
        "resolution must be 'known_changed' or 'known_unchanged'."
      );
    }
    if (typeof rationale !== 'string' || rationale.trim().length === 0) {
      throw new TypeError('rationale must be a non-empty string.');
    }

    const input = {
      incidentRequestId,
      expectedRevision,
      resolution,
      rationale: rationale.trim()
    };
    if (evidence !== undefined) input.evidence = evidence;

    return this.execute(
      'core.target.incident.resolve',
      input,
      { ...options, useLease: true }
    );
  }

  async status(options = {}) {
    return this.execute(
      'core.target.status',
      {},
      options
    );
  }

  async snapshot(options = {}) {
    return this.execute(
      'core.target.snapshot',
      {},
      options
    );
  }

  async capabilities(options = {}) {
    return this.execute(
      'core.target.capabilities',
      {},
      options
    );
  }

  async searchOperations(query = {}, options = {}) {
    return this.execute('core.target.operations.search', query, options);
  }

  async scriptCodecStatus(options = {}) {
    return this.execute(
      'script.codec.status',
      {},
      options
    );
  }

  async comGet(path, options = {}) {
    if (typeof path !== 'string' || path.length === 0) {
      throw new TypeError('path must be a non-empty string.');
    }

    return this.execute(
      'com.get',
      { path },
      options
    );
  }

  async comCallRead(path, args = [], options = {}) {
    if (typeof path !== 'string' || path.length === 0) {
      throw new TypeError('path must be a non-empty string.');
    }
    if (!Array.isArray(args)) {
      throw new TypeError('args must be an array.');
    }

    return this.execute(
      'com.call.read',
      { path, args },
      options
    );
  }

  async comSet(path, value, options = {}) {
    this.#requireLease();
    if (typeof path !== 'string' || !path.trim()) throw new TypeError('path must be a non-empty string.');
    if (value === undefined) throw new TypeError('value must be provided (null is allowed).');
    return this.execute('com.set', { path, value }, { ...options, useLease: true });
  }

  async comCall(path, args = [], options = {}) {
    this.#requireLease();
    if (typeof path !== 'string' || !path.trim()) throw new TypeError('path must be a non-empty string.');
    if (!Array.isArray(args)) throw new TypeError('args must be an array.');
    return this.execute('com.call', { path, args }, { ...options, useLease: true });
  }

  async pluginMessage(plugin, selector, input = '', options = {}) {
    this.#requireLease();
    if (typeof plugin !== 'string' || plugin.trim().length === 0) {
      throw new TypeError('plugin must be a non-empty string.');
    }
    if (typeof selector !== 'string' || selector.trim().length === 0) {
      throw new TypeError('selector must be a non-empty string.');
    }
    if (typeof input !== 'string') {
      throw new TypeError('input must be a string.');
    }

    return this.execute(
      'plugin.message',
      {
        plugin: plugin.trim(),
        selector: selector.trim(),
        input
      },
      { ...options, useLease: true }
    );
  }

  async openDebugger(input = {}, options = {}) {
    this.#requireLease();
    validatePlainObject(input, 'input');
    if (Object.hasOwn(input, 'sessionId') || Object.hasOwn(input, 'command')) {
      throw new TypeError(
        'debugger open input must not contain sessionId or command.'
      );
    }

    return this.#usingLease(async () => {
      const result = await this.execute(
        'debug.session.open',
        input,
        { ...options, useLease: true }
      );
      if (result?.ok !== true) {
        return { result, session: null };
      }

      const payload = unwrapProtocolValue(result.result);
      if (
        payload == null ||
        typeof payload !== 'object' ||
        typeof payload.sessionId !== 'string' ||
        payload.sessionId.length === 0
      ) {
        throw new Error(
          'debug.session.open completed without a valid sessionId.'
        );
      }

      return {
        result,
        session: new ComToolDebugSession(this, payload.sessionId, payload)
      };
    });
  }

  async runFile(options = {}) {
    return this.#usingLease(() => this.#runner.runFile(
      bindScriptOptions(options, this.target, this.#leaseId)
    ));
  }

  async runEval(options = {}) {
    return this.#usingLease(() => this.#runner.runEval(
      bindScriptOptions(options, this.target, this.#leaseId)
    ));
  }

  async testFile(options = {}) {
    return this.#usingLease(() => this.#runner.testFile(
      bindScriptOptions(options, this.target, this.#leaseId)
    ));
  }

  async testEval(options = {}) {
    return this.#usingLease(() => this.#runner.testEval(
      bindScriptOptions(options, this.target, this.#leaseId)
    ));
  }

  #ensureLeaseStable() {
    if (this.#leaseTransition) throw new Error('Target lease transition is in progress; await it before using or changing the lease.');
  }

  #ensureLeaseIdle() {
    this.#ensureLeaseStable();
    if (this.#leaseUsers !== 0) {
      throw new Error('Lease-bound work is in flight; await settlement before changing the lease.');
    }
  }

  async #usingLease(action) {
    this.#ensureLeaseStable();
    this.#leaseUsers++;
    try { return await action(); }
    finally { this.#leaseUsers--; }
  }

  async #transitionLease(action) {
    this.#ensureLeaseIdle();
    this.#leaseTransition = true;
    try { return await action(); }
    finally { this.#leaseTransition = false; }
  }

  #requireLease() {
    this.#ensureLeaseStable();
    if (this.#leaseId === null) {
      throw new Error(
        'Target session has no bound lease.'
      );
    }
    return this.#leaseId;
  }
}

export class ComToolDebugSession {
  #targetSession;
  #sessionId;
  #openInfo;
  #closed = false;
  #closing = false;
  #commands = 0;
  #leaseId;

  constructor(targetSession, sessionId, openInfo = null) {
    if (!(targetSession instanceof ComToolTargetSession)) {
      throw new TypeError(
        'targetSession must be a ComToolTargetSession.'
      );
    }
    if (typeof sessionId !== 'string' || sessionId.length === 0) {
      throw new TypeError('sessionId must be a non-empty string.');
    }

    if (targetSession.leaseId === null) throw new Error('Debugger session requires a bound lease.');
    this.#targetSession = targetSession;
    this.#leaseId = targetSession.leaseId;
    this.#sessionId = sessionId;
    this.#openInfo = structuredClone(openInfo);
  }

  get sessionId() {
    return this.#sessionId;
  }

  get openInfo() {
    return structuredClone(this.#openInfo);
  }

  get closed() {
    return this.#closed;
  }

  async command(command, input = {}, options = {}) {
    this.#ensureOpen();
    if (typeof command !== 'string' || command.trim().length === 0) {
      throw new TypeError('command must be a non-empty string.');
    }
    validatePlainObject(input, 'input');
    if (Object.hasOwn(input, 'sessionId') || Object.hasOwn(input, 'command')) {
      throw new TypeError(
        'debugger command input must not override sessionId or command.'
      );
    }

    this.#commands++;
    try {
      return await this.#targetSession.execute(
        'debug.session.command',
        { ...input, sessionId: this.#sessionId, command: command.trim() },
        { ...options, useLease: true }
      );
    } finally { this.#commands--; }
  }

  eval(source, input = {}, options = {}) {
    if (typeof source !== 'string') {
      throw new TypeError('source must be a string.');
    }
    return this.command(
      'eval',
      mergeDebugInput(input, { source }),
      options
    );
  }

  setBreakpoints(breakpoints, input = {}, options = {}) {
    if (!Array.isArray(breakpoints)) {
      throw new TypeError('breakpoints must be an array.');
    }
    return this.command(
      'set-breakpoints',
      mergeDebugInput(input, { breakpoints }),
      options
    );
  }

  getBreakpoints(input = {}, options = {}) {
    return this.command('get-breakpoints', input, options);
  }

  getBreak(input = {}, options = {}) {
    return this.command('get-break', input, options);
  }

  getFrame(input = {}, options = {}) {
    return this.command('get-frame', input, options);
  }

  setFrame(frame = 0, input = {}, options = {}) {
    if (!Number.isInteger(frame) || frame < 0) {
      throw new TypeError('frame must be a non-negative integer.');
    }
    return this.command(
      'set-frame',
      mergeDebugInput(input, { frame }),
      options
    );
  }

  getProperties(input = {}, options = {}) {
    return this.command('get-properties', input, options);
  }

  resume(input = {}, options = {}) {
    return this.command('continue', input, options);
  }

  pause(input = {}, options = {}) {
    return this.command('break', input, options);
  }

  halt(input = {}, options = {}) {
    return this.command('halt', input, options);
  }

  stepOver(input = {}, options = {}) {
    return this.command('stepover', input, options);
  }

  stepInto(input = {}, options = {}) {
    return this.command('stepinto', input, options);
  }

  stepOut(input = {}, options = {}) {
    return this.command('stepout', input, options);
  }

  async close(options = {}) {
    this.#ensureOpen();
    if (this.#commands !== 0) throw new Error('Debugger commands are in flight; await settlement before closing.');
    this.#closing = true;
    try {
      const result = await this.#targetSession.execute(
        'debug.session.close',
        { sessionId: this.#sessionId },
        { ...options, useLease: true }
      );
      if (result?.ok === true) this.#closed = true;
      return result;
    } finally { this.#closing = false; }
  }

  #ensureOpen() {
    if (this.#closed) {
      throw new Error('Debugger session is already closed.');
    }
    if (this.#closing) throw new Error('Debugger session close is in progress.');
    if (this.#targetSession.leaseId !== this.#leaseId) {
      throw new Error('Debugger session belongs to a different lease; refusing silent rebinding.');
    }
  }
}

function bindScriptOptions(
  options,
  target,
  boundLeaseId
) {
  if (options == null || typeof options !== 'object') {
    throw new TypeError('options must be an object.');
  }

  if (
    options.target !== undefined ||
    options.targetId !== undefined ||
    options.host !== undefined
  ) {
    throw new TypeError(
      'Target-bound session methods do not accept target, targetId, or host overrides.'
    );
  }

  if (
    boundLeaseId !== null &&
    options.leaseId !== undefined &&
    options.leaseId !== boundLeaseId
  ) {
    throw new Error(
      'Script operation leaseId conflicts with the target session lease.'
    );
  }

  return {
    ...options,
    target,
    host: target.target.host,
    leaseId: options.leaseId ?? boundLeaseId ?? undefined
  };
}

function validatePlainObject(value, name) {
  if (
    value == null ||
    typeof value !== 'object' ||
    Array.isArray(value)
  ) {
    throw new TypeError(`${name} must be an object.`);
  }
}

function mergeDebugInput(input, required) {
  validatePlainObject(input, 'input');
  for (const key of Object.keys(required)) {
    if (input[key] !== undefined) {
      throw new TypeError(
        `debugger input must not override ${key}.`
      );
    }
  }
  return {
    ...input,
    ...required
  };
}

function mergePolicy(
  policy,
  boundLeaseId
) {
  if (
    policy !== undefined &&
    (
      policy === null ||
      typeof policy !== 'object' ||
      Array.isArray(policy)
    )
  ) {
    throw new TypeError('policy must be an object.');
  }

  if (policy?.leaseId !== undefined) validateLeaseId(policy.leaseId);
  if (boundLeaseId === null) {
    return policy === undefined ? undefined : { ...policy };
  }

  if (
    policy?.leaseId !== undefined &&
    policy.leaseId !== boundLeaseId
  ) {
    throw new Error(
      'Operation policy leaseId conflicts with the target session lease.'
    );
  }

  return {
    ...(policy ?? {}),
    leaseId: boundLeaseId
  };
}

function validateTarget(target) {
  if (
    target == null ||
    typeof target !== 'object' ||
    target.target == null ||
    typeof target.target !== 'object' ||
    typeof target.target.host !== 'string' ||
    target.target.host.length === 0 ||
    typeof target.target.id !== 'string' ||
    target.target.id.length === 0 ||
    target.identity == null ||
    !Number.isInteger(target.identity.processId) ||
    typeof target.identity.processStartedAt !== 'string' ||
    target.identity.processStartedAt.length === 0
  ) {
    throw new TypeError(
      'target must be a strong target selection with target and PID/start-time identity.'
    );
  }
}

function validateIncidentRequestId(incidentRequestId) {
  if (
    typeof incidentRequestId !== 'string' ||
    incidentRequestId.length === 0 ||
    incidentRequestId.length > 512
  ) {
    throw new TypeError(
      'incidentRequestId must be a non-empty string of at most 512 characters.'
    );
  }
}

function validateExpectedRevision(expectedRevision) {
  if (
    !Number.isSafeInteger(expectedRevision) ||
    expectedRevision < 0
  ) {
    throw new TypeError(
      'expectedRevision must be a non-negative safe integer.'
    );
  }
}

function validateOptionalLeaseId(leaseId) {
  if (leaseId === null || leaseId === undefined) return;
  validateLeaseId(leaseId);
}

function validateLeaseId(leaseId) {
  if (typeof leaseId !== 'string' || leaseId.length === 0) {
    throw new TypeError('leaseId must be a non-empty string.');
  }
}

import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import test from 'node:test';
import { ComToolClient, unwrapProtocolValue } from '../lib/client.mjs';

const fake = fileURLToPath(new URL('./fake-stdio.mjs', import.meta.url));
const createClient = (args = [fake]) => new ComToolClient({
  transportCommand: { command: process.execPath, args }
});

test('abandoned request ID cannot consume its predecessor response', async () => {
  const client = createClient();
  try {
    await client.start();
    const id = 'late-response-id';
    const orphan = new Promise(resolve => {
      client.on('event', event => {
        if (event.event === 'response.orphaned' && event.id === id) resolve(event);
      });
    });
    await assert.rejects(client.execute('delay.echo',
      { value: 'original', delayMs: 150 }, { id, responseTimeoutMs: 5 }),
      error => error.kind === 'response_wait_timeout' && error.submitted);
    await assert.rejects(client.execute('delay.echo',
      { value: 'replacement', delayMs: 1 }, { id }),
      error => error.kind === 'request_id_unsettled' && !error.submitted);
    const independent = await client.execute('delay.echo', { value: 'independent' });
    assert.equal(unwrapProtocolValue(independent.result).value, 'independent');
    await orphan;
    const replacement = await client.execute('delay.echo', { value: 'replacement' }, { id });
    assert.equal(unwrapProtocolValue(replacement.result).value, 'replacement');
  } finally {
    await client.close();
  }
});

test('closed client cannot restart through cached start promise', async () => {
  const client = createClient();
  await client.start();
  await client.close();
  assert.equal(client.started, false);
  await assert.rejects(client.start(), error => error.kind === 'client_closed');
  await assert.rejects(client.execute('delay.echo'),
    error => error.classification === 'transport_not_sent' && !error.submitted);
});

test('same-ID response with wrong operation is ambiguous, not successful', async () => {
  const client = createClient(['-e', `
    const rl = require('node:readline').createInterface({input: process.stdin});
    rl.on('line', line => {
      const request = JSON.parse(line);
      console.log(JSON.stringify({protocolVersion: 1, id: request.id,
        operation: 'wrong.operation', ok: true}));
    });
  `]);
  try {
    await assert.rejects(client.execute('delay.echo', {}, {responseTimeoutMs: 2000}),
      error => error.kind === 'transport_response_mismatch' &&
        error.classification === 'transport_ambiguous' && error.submitted);
  } finally {
    await client.close();
  }
});

test('stdio stream errors fail closed and permit only next-request recovery', async () => {
  let child;
  const client = new ComToolClient({
    transportCommand: { command: process.execPath, args: [fake] },
    spawnImpl: (...args) => (child = spawn(...args))
  });
  try {
    await client.start();
    const submitted = new Promise(resolve => {
      client.on('event', event => {
        if (event.event === 'request.submitted' && event.id === 'broken-stdin') resolve();
      });
    });
    const pending = client.execute('delay.echo',
      { value: 'old', delayMs: 500 }, { id: 'broken-stdin' });
    const rejection = assert.rejects(pending, error =>
      error.kind === 'transport_process_error' &&
      error.classification === 'transport_ambiguous' && error.submitted);
    await submitted;
    child.stdin.emit('error', new Error('synthetic EPIPE'));
    await rejection;
    const result = await client.execute('delay.echo', { value: 'fresh' });
    assert.equal(unwrapProtocolValue(result.result).value, 'fresh');
  } finally {
    await client.close();
  }
});

test('delayed write callback from old child cannot fault replacement request', async () => {
  let firstCallback;
  let spawnCount = 0;
  const client = new ComToolClient({
    transportCommand: { command: process.execPath, args: [fake] },
    spawnImpl: (...args) => {
      const child = spawn(...args);
      if (++spawnCount === 1) {
        const original = child.stdin.write.bind(child.stdin);
        child.stdin.write = (frame, encoding, callback) => {
          firstCallback = callback;
          return original(frame, encoding);
        };
      }
      return child;
    }
  });
  try {
    await assert.rejects(client.execute('crash.after-read', {}, { id: 'reused' }),
      error => error.kind === 'transport_exited' && error.submitted);
    const submitted = new Promise(resolve => {
      client.on('event', event => {
        if (event.event === 'request.submitted' && event.id === 'reused') resolve();
      });
    });
    const next = client.execute('delay.echo', { value: 'new', delayMs: 100 }, { id: 'reused' });
    await submitted;
    firstCallback(new Error('late callback'));
    assert.equal(unwrapProtocolValue((await next).result).value, 'new');
    assert.equal(spawnCount, 2);
  } finally {
    await client.close();
  }
});

test('diagnostic observers cannot corrupt request settlement', async () => {
  const client = createClient();
  const observed = [];
  client.on('event', () => { throw new Error('observer failure'); });
  client.on('event', event => observed.push(event.event));
  try {
    const result = await client.execute('delay.echo', { value: 'ok' }, { responseTimeoutMs: 2000 });
    assert.equal(unwrapProtocolValue(result.result).value, 'ok');
    assert.ok(observed.includes('transport.started'));
    assert.ok(observed.includes('request.submitted'));
    assert.ok(observed.includes('response.received'));
  } finally {
    await client.close();
  }
});

test('oversized stderr line is truncated and subsequent diagnostics survive', async () => {
  const client = createClient(['-e', `
    const rl = require('node:readline').createInterface({input: process.stdin});
    rl.on('line', line => {
      const request = JSON.parse(line);
      process.stderr.write('x'.repeat(100000) + '\\nnext-diagnostic\\n');
      process.stdout.write(JSON.stringify({protocolVersion: 1, id: request.id,
        operation: request.operation, ok: true}) + '\\n');
    });
  `]);
  const diagnostics = [];
  const observedNext = new Promise(resolve => {
    client.on('event', event => {
      if (event.event !== 'transport.stderr') return;
      diagnostics.push(event);
      if (event.message === 'next-diagnostic') resolve();
    });
  });
  try {
    await client.execute('core.test', {}, { responseTimeoutMs: 2000 });
    await observedNext;
    assert.equal(diagnostics.length, 2);
    assert.equal(diagnostics[0].truncated, true);
    assert.equal(diagnostics[0].message.length, 16 * 1024);
    assert.equal(diagnostics[1].message, 'next-diagnostic');
  } finally {
    await client.close();
  }
});

test('request wire identity and input are pinned before admission and through late settlement', async () => {
  const client = createClient();
  const request = { protocolVersion: 1, id: 'pinned-original', operation: 'delay.echo',
    input: { value: 'original', delayMs: 40 } };
  try {
    const pending = client.request(request, { responseTimeoutMs: 2000 });
    request.id = 'changed-before-start';
    request.operation = 'crash.after-read';
    request.input.value = 'changed';
    const result = await pending;
    assert.equal(result.id, 'pinned-original');
    assert.equal(result.operation, 'delay.echo');
    assert.equal(unwrapProtocolValue(result.result).value, 'original');
  } finally { await client.close(); }
});

test('invalid wire request is rejected without spawning transport', async () => {
  let spawns = 0;
  const client = new ComToolClient({
    transportCommand: { command: process.execPath, args: [fake] },
    spawnImpl: (...args) => { spawns++; return spawn(...args); }
  });
  try {
    await assert.rejects(client.request({
      protocolVersion: 1, id: 'custom-json', operation: 'delay.echo',
      toJSON() { return { protocolVersion: 1, id: 'other', operation: 'crash.after-read' }; }
    }), TypeError);
    await assert.rejects(client.execute('delay.echo', { value: 'x'.repeat(1048576) }, { id: 'oversize' }),
      error => error.kind === 'request_frame_too_large' && error.requestId === 'oversize' && !error.submitted);
    assert.equal(spawns, 0);
  } finally { await client.close(); }
});

test('async diagnostic listeners cannot create an unhandled rejection', async () => {
  const client = createClient();
  client.on('event', async () => { throw new Error('async diagnostic failure'); });
  try {
    const result = await client.execute('delay.echo', { value: 'ok' });
    assert.equal(unwrapProtocolValue(result.result).value, 'ok');
    await new Promise(resolve => setImmediate(resolve));
  } finally { await client.close(); }
});
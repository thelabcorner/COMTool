import assert from 'node:assert/strict';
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

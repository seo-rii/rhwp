import assert from 'node:assert/strict';
import { once } from 'node:events';
import { createServer } from 'node:http';
import test from 'node:test';
import { checkProofreading, createHttpProofreadingEngine } from '../proofreading.js';

const text = '🙂 할수 없읍니다.';
const request = { schemaVersion: 1, language: 'ko-KR', text };
const insertion = { start: 3, end: 3, original: '', replacements: [' '] };
const correction = {
  start: 5, end: 9, original: '없읍니다', replacements: ['없습니다', '없음'],
  ruleId: 'word', message: '교정',
};
const result = { schemaVersion: 1, diagnostics: [insertion, correction] };

test('checks the snapshot with a local engine and preserves scalar ranges and preference order', async () => {
  const { signal } = new AbortController();
  const localEngine = (input, options) => {
    assert.deepEqual(input, { ...request, language: 'ko' });
    assert.equal(options.signal, signal);
    return result;
  };
  assert.deepEqual(await checkProofreading(localEngine, text, { language: 'ko', signal }), result);
});

test('rejects malformed requests, versions and diagnostics', async () => {
  const unexpected = () => assert.fail('Invalid input reached the engine');
  await assert.rejects(checkProofreading(unexpected, '\uD800'), TypeError);
  await assert.rejects(checkProofreading(unexpected, text, { language: '  ' }), TypeError);

  for (const reply of [
    null,
    { ...result, schemaVersion: '1' },
    { ...result, schemaVersion: 2 },
    { schemaVersion: 1 },
    { schemaVersion: 1, diagnostics: [null] },
    ...[
      { start: 6, end: 10 },
      { start: -1 },
      { end: 11 },
      { start: 5.5 },
      { original: '없습니다' },
      { replacements: [null] },
      { replacements: ['\uDC00'] },
      { ruleId: 1 },
    ].map(properties => ({
      schemaVersion: 1, diagnostics: [{ ...correction, ...properties }],
    })),
  ]) {
    await assert.rejects(checkProofreading(() => reply, text), TypeError);
  }
});

test('aborts before dispatch and discards a response after cancellation', async () => {
  const controller = new AbortController();
  const { signal } = controller;
  await assert.rejects(checkProofreading(() => {
    controller.abort();
    return result;
  }, text, { signal }), { name: 'AbortError' });
  await assert.rejects(checkProofreading(() => {
    assert.fail('Cancelled input reached the engine');
  }, text, { signal }), { name: 'AbortError' });
});

test('round-trips the versioned text and diagnostics over HTTP', async t => {
  const calls = [];
  const server = createServer(async (incoming, outgoing) => {
    let body = '';
    incoming.setEncoding('utf8');
    for await (const chunk of incoming) body += chunk;
    calls.push({ url: incoming.url, method: incoming.method, headers: incoming.headers, body });
    outgoing.writeHead(200, { 'Content-Type': 'application/json', Connection: 'close' });
    outgoing.end(JSON.stringify(result));
  });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  t.after(() => new Promise(resolve => server.close(resolve)));

  const engine = createHttpProofreadingEngine(`http://127.0.0.1:${server.address().port}/proofreading`);
  assert.deepEqual(await checkProofreading(engine, text), result);
  assert.equal(calls.length, 1);
  assert.equal(calls[0].url, '/proofreading');
  assert.equal(calls[0].method, 'POST');
  assert.equal(calls[0].headers['content-type'], 'application/json');
  assert.deepEqual(JSON.parse(calls[0].body), request);
});

test('passes abort signals through fetch and omits response bodies from errors', async () => {
  const controller = new AbortController();
  const { signal } = controller;
  const delayed = createHttpProofreadingEngine('/proofreading', {
    fetch: async (_url, options) => {
      assert.equal(options.signal, signal);
      controller.abort();
      throw signal.reason;
    },
  });
  await assert.rejects(checkProofreading(delayed, text, { signal }), { name: 'AbortError' });

  for (const status of [200, 503]) {
    const broken = createHttpProofreadingEngine('/proofreading', {
      fetch: async () => new Response(text, { status }),
    });
    await assert.rejects(checkProofreading(broken, text), error => {
      assert.doesNotMatch(error.message, /없읍니다/);
      assert.match(error.message, /Invalid proofreading response|status 503/);
      return true;
    });
  }

  const invalidUtf8 = createHttpProofreadingEngine('/proofreading', {
    fetch: async () => new Response(Buffer.concat([
      Buffer.from('{"schemaVersion":1,"diagnostics":[{"start":0,"end":0,"original":"","replacements":["'),
      Buffer.from([0xff]),
      Buffer.from('"]}]}'),
    ])),
  });
  await assert.rejects(checkProofreading(invalidUtf8, text), { message: 'Invalid proofreading response.' });
});

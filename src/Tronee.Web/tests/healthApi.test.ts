import assert from 'node:assert/strict';
import { test } from 'node:test';
import { checkLiveness } from '../src/features/foundation/healthApi.ts';

test('requests same-origin liveness with the site cookie and no cached response', async (t) => {
  const liveResponse: typeof fetch = async () =>
    Response.json({ status: 'healthy' });
  const request = t.mock.method(globalThis, 'fetch', liveResponse);

  assert.equal(await checkLiveness(), 'available');
  assert.equal(request.mock.callCount(), 1);
  const call = request.mock.calls[0];
  assert.ok(call);
  const [path, init] = call.arguments;
  assert.equal(path, '/health/live');
  assert.equal(init?.method, 'GET');
  // Cloudflare Access on Development needs its cookie on this request.
  assert.equal(init?.credentials, 'same-origin');
  assert.equal(new Headers(init?.headers).has('Authorization'), false);
  assert.equal(init?.mode, 'same-origin');
  assert.equal(init?.cache, 'no-store');
  assert.equal(init?.redirect, 'error');
  assert.ok(init?.signal instanceof AbortSignal);
});

test('rejects the HTML fallback from a static server', async (t) => {
  t.mock.method(
    globalThis,
    'fetch',
    async () =>
      new Response('<h1>Tronee</h1>', {
        headers: { 'Content-Type': 'text/html; charset=UTF-8' },
      }),
  );

  assert.equal(await checkLiveness(), 'unavailable');
});

test('returns a safe state for a failed HTTP response', async (t) => {
  t.mock.method(globalThis, 'fetch', async () =>
    Response.json({ detail: 'synthetic diagnostic detail' }, { status: 503 }),
  );

  assert.equal(await checkLiveness(), 'unavailable');
});

test('rejects an unexpected liveness result even when HTTP succeeds', async (t) => {
  t.mock.method(globalThis, 'fetch', async () =>
    Response.json({ status: 'unhealthy' }),
  );

  assert.equal(await checkLiveness(), 'unavailable');
});

test('rejects malformed JSON from the liveness endpoint', async (t) => {
  t.mock.method(
    globalThis,
    'fetch',
    async () =>
      new Response('{', { headers: { 'Content-Type': 'application/json' } }),
  );

  assert.equal(await checkLiveness(), 'unavailable');
});

test('returns a safe state for a network failure', async (t) => {
  t.mock.method(globalThis, 'fetch', async () => {
    throw new TypeError('synthetic connection failure');
  });

  assert.equal(await checkLiveness(), 'unavailable');
});

test('reports a timeout once the request deadline is reached', async (t) => {
  const controller = new AbortController();
  const timeout: typeof AbortSignal.timeout = () => controller.signal;
  const deadline = t.mock.method(AbortSignal, 'timeout', timeout);
  const abortRequest: typeof fetch = async (_url, init) => {
    controller.abort();
    init?.signal?.throwIfAborted();
    assert.fail('Expected the request signal to abort');
  };
  t.mock.method(globalThis, 'fetch', abortRequest);

  assert.equal(await checkLiveness(), 'timeout');
  assert.deepEqual(deadline.mock.calls[0]?.arguments, [5_000]);
});

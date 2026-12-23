import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  createIdentityApi,
  IdentityError,
} from '../../src/features/identity/identityApi.ts';

test('registration sends the request marker and leaves cookies to the browser', async () => {
  let called = false;
  const api = createIdentityApi(async (path, init) => {
    called = true;
    assert.equal(path, '/api/auth/register');
    assert.equal(init?.method, 'POST');
    assert.equal(init?.credentials, 'same-origin');
    assert.equal(init?.cache, 'no-store');
    assert.equal(init?.redirect, 'error');
    assert.equal(new Headers(init?.headers).get('X-Tronee-Session'), '1');
    assert.equal(
      new Headers(init?.headers).get('Content-Type'),
      'application/json',
    );
    return new Response(null, { status: 202 });
  });
  await api.register({
    email: 'fixture@example.invalid',
    displayName: 'Người thuê thử',
    password: ['synthetic', 'registration'].join('-'),
  });
  assert.equal(called, true);
});

test('logout sends optional sessionId, requires HTTP 204, rejects unexpected 2xx, and surfaces 409 session_superseded', async () => {
  for (const status of [200, 201, 202] as const) {
    const api = createIdentityApi(async () => new Response(null, { status }));
    await assert.rejects(api.logout(), (error: unknown) => {
      assert.ok(error instanceof IdentityError);
      assert.equal(error.status, 502);
      assert.equal(error.code, 'response_invalid');
      return true;
    });
  }

  let capturedBody: string | undefined;
  let capturedContentType: string | null = null;
  const okApi = createIdentityApi(async (_path, init) => {
    capturedBody = typeof init?.body === 'string' ? init.body : undefined;
    capturedContentType = new Headers(init?.headers).get('Content-Type');
    return new Response(null, { status: 204 });
  });
  const sid = '11111111-1111-1111-1111-111111111111';
  const response = await okApi.logout(sid);
  assert.equal(response.status, 204);
  assert.equal(capturedContentType, 'application/json');
  assert.deepEqual(JSON.parse(capturedBody!), { sessionId: sid });

  const supersededApi = createIdentityApi(async () =>
    Response.json({ code: 'session_superseded' }, { status: 409 }),
  );
  await assert.rejects(supersededApi.logout(sid), (error: unknown) => {
    assert.ok(error instanceof IdentityError);
    assert.equal(error.status, 409);
    assert.equal(error.code, 'session_superseded');
    return true;
  });

  const unauthorizedApi = createIdentityApi(async () =>
    Response.json({ code: 'session_invalid' }, { status: 401 }),
  );
  await assert.rejects(unauthorizedApi.logout(sid), { status: 401 });
});

test('logout sends the bearer token, and refresh reports a 401 before its body settles', async () => {
  let authorization: string | null = null;
  const api = createIdentityApi(async (_path, init) => {
    authorization = new Headers(init?.headers).get('Authorization');
    return new Response(null, { status: 204 });
  });
  await api.logout('11111111-1111-1111-1111-111111111111', 'token-a');
  assert.equal(authorization, 'Bearer token-a');

  // The body of a 401 says nothing more, so nobody waits for it.
  let cancelled = false;
  const slow = createIdentityApi(
    async () =>
      new Response(
        new ReadableStream({
          cancel() {
            cancelled = true;
          },
        }),
        { status: 401 },
      ),
  );
  let reported = false;
  const refresh = slow.refresh(() => {
    reported = true;
  });
  await assert.rejects(refresh, { status: 401, code: 'session_invalid' });
  assert.deepEqual(
    { reported, cancelled },
    { reported: true, cancelled: true },
  );
});

test('login, refresh and logout drop the body of an answer they cannot use', async (t) => {
  const json = 'application/json';
  for (const [name, status, type, code] of [
    ['login', 201, json, 'response_invalid'],
    ['login', 200, 'text/html', 'response_invalid'],
    ['login', 502, 'text/html', 'request_failed'],
    ['login', 401, 'application/problem+json', 'credentials_invalid'],
    ['refresh', 201, json, 'response_invalid'],
    ['refresh', 200, 'text/html', 'response_invalid'],
    ['refresh', 502, 'text/html', 'request_failed'],
    ['refresh', 401, 'application/problem+json', 'session_invalid'],
    ['logout', 200, json, 'response_invalid'],
    ['logout', 502, 'text/html', 'request_failed'],
    ['logout', 401, 'application/problem+json', 'session_invalid'],
  ] as const) {
    await t.test([name, status, type].join(' '), async () => {
      let cancelled = false;
      const api = createIdentityApi(
        async () =>
          new Response(
            new ReadableStream({
              cancel() {
                cancelled = true;
                // A failing cleanup must not surface as an unhandled rejection.
                throw new Error('cancel failed');
              },
            }),
            { status, headers: { 'Content-Type': type } },
          ),
      );
      const call =
        name === 'login'
          ? api.login({ email: 'fixture@example.invalid', password: 'x' })
          : api[name]();
      const late = new Promise((_resolve, reject) =>
        setTimeout(() => reject(new Error('Still reading the body')), 50),
      );
      await assert.rejects(Promise.race([call, late]), { code });
      assert.equal(cancelled, true);
    });
  }
});

test('an error with a JSON body keeps its code', async () => {
  const api = createIdentityApi(async () =>
    Response.json(
      { code: 'email_verification_required' },
      {
        status: 403,
        headers: { 'Content-Type': 'application/problem+json; charset=utf-8' },
      },
    ),
  );
  await assert.rejects(
    api.login({ email: 'fixture@example.invalid', password: 'x' }),
    { status: 403, code: 'email_verification_required' },
  );
});

test('a request ends after 15 seconds unless its page asks for more', async (t) => {
  const limits: number[] = [];
  t.mock.method(AbortSignal, 'timeout', (limit: number) => {
    limits.push(limit);
    return new AbortController().signal;
  });
  const sent: (RequestInit | undefined)[] = [];
  const api = createIdentityApi(async (_path, init) => {
    sent.push(init);
    return new Response(null, { status: 204 });
  });
  await api.protectedRequest('/api/catalog', 'token');
  await api.protectedRequest('/api/files/1', 'token', { timeoutMs: 120_000 });
  assert.deepEqual(limits, [15_000, 120_000]);
  assert.ok(!('timeoutMs' in (sent[1] ?? {})));
});

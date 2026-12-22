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

  let endBody = () => {};
  const slowBody = new ReadableStream({
    start(controller) {
      endBody = () => controller.close();
    },
  });
  const slow = createIdentityApi(
    async () => new Response(slowBody, { status: 401 }),
  );
  let reported = false;
  let settled = false;
  const refresh = slow
    .refresh(() => {
      reported = true;
    })
    .catch((error: unknown) => {
      settled = true;
      return error;
    });
  await new Promise((resolve) => setTimeout(resolve, 0));
  assert.deepEqual({ reported, settled }, { reported: true, settled: false });
  endBody();
  assert.ok((await refresh) instanceof IdentityError);
});

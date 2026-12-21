import assert from 'node:assert/strict';
import { test } from 'node:test';
import { createIdentityApi } from '../../src/features/identity/identityApi.ts';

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

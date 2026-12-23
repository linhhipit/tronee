import assert from 'node:assert/strict';
import { test } from 'node:test';
import { createAccountRequest } from '../../src/features/identity/accountRequest.ts';
import {
  createIdentityApi,
  IdentityError,
} from '../../src/features/identity/identityApi.ts';
import { createAccountSession } from '../../src/features/identity/session.ts';

function access(sid: string, token: string, sub: string) {
  const claims = Buffer.from(JSON.stringify({ sid, sub })).toString(
    'base64url',
  );
  return {
    accessToken: ['fixture', claims, token].join('.'),
    expiresAt: new Date(Date.now() + 60_000).toISOString(),
  };
}

const invalid = (error: unknown) =>
  error instanceof IdentityError && error.code === 'session_invalid';

// A server with one account. login() starts another session of that account.
async function signedIn() {
  const sent: string[] = [];
  let logins = 0;
  let rights = ['tenant'];
  let hold: Promise<void> | null = null;
  const api = createIdentityApi(async (path, init) => {
    const url = String(path);
    if (url === '/api/auth/login')
      return Response.json(access(`sid-${++logins}`, `t${logins}`, 'user-1'));
    if (url === '/api/auth/logout') return new Response(null, { status: 204 });
    if (url === '/api/auth/me')
      return Response.json({
        id: 'user-1',
        email: 'synth@example.invalid',
        displayName: 'Nguyễn Minh Thử',
      });
    if (url === '/api/auth/workspaces')
      return Response.json({
        allowedWorkspaces: rights,
        adminPermissions: [],
        requiresAdminMfa: false,
      });
    sent.push(`${init?.method ?? 'GET'} ${url}`);
    if (hold) await hold;
    return Response.json({ url });
  });
  const session = createAccountSession(api, (operation) => operation());
  const login = () =>
    session.login({ email: 'synth@example.invalid', password: 'synthetic' });
  await login();
  function account() {
    const state = session.snapshot();
    assert.ok(state.kind === 'active');
    return state.account;
  }
  return {
    session,
    sent,
    login,
    account,
    async promote() {
      rights = ['tenant', 'landlord'];
      await session.refreshWorkspaces(account().key);
    },
    holdAnswers(until: Promise<void> | null) {
      hold = until;
    },
  };
}

test('new rights keep the session identity, so its request function still works', async () => {
  const user = await signedIn();
  const before = user.account();
  const request = createAccountRequest(user.session, before.session);
  await user.promote();

  assert.notEqual(user.account().key, before.key);
  assert.equal(user.account().session, before.session);
  assert.equal((await request('/api/notifications')).status, 200);
});

test('a request function never works for a later session, also of the same account', async () => {
  const user = await signedIn();
  const before = user.account();
  const request = createAccountRequest(user.session, before.session);
  await user.session.logout();
  await assert.rejects(request('/api/notifications'), invalid);

  await user.login();
  assert.equal(user.account().profile.id, before.profile.id);
  assert.notEqual(user.account().session, before.session);
  await assert.rejects(request('/api/notifications'), invalid);
  assert.deepEqual(user.sent, []);
});

test('a read that new rights overtake arrives, and a write is never sent twice', async () => {
  for (const method of ['GET', 'POST']) {
    const user = await signedIn();
    const request = createAccountRequest(user.session, user.account().session);
    let release!: () => void;
    user.holdAnswers(new Promise<void>((resolve) => (release = resolve)));
    const result = request('/api/item', { method }).then(
      (response) => response.status,
      (error: unknown) => {
        assert.ok(error instanceof IdentityError);
        return error.code;
      },
    );
    while (user.sent.length === 0)
      await new Promise((resolve) => setTimeout(resolve, 0));
    await user.promote();
    user.holdAnswers(null);
    release();

    const outcome = await result;
    if (method === 'GET') {
      assert.equal(outcome, 200);
    } else {
      assert.equal(user.sent.length, 1, `outcome ${outcome}`);
    }
  }
});

test('an aborted read is not sent again', async () => {
  const user = await signedIn();
  const request = createAccountRequest(user.session, user.account().session);
  await assert.rejects(
    request('/api/item', { signal: AbortSignal.abort() }),
    (error: Error) => error.name === 'AbortError',
  );
  assert.ok(user.sent.length <= 1);
});

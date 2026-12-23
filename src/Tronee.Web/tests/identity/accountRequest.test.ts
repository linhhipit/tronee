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
  let refresh: Promise<void> | null = null;
  let renewals = 0;
  const rejected = new Set<string>();
  const bearer = (init: RequestInit) =>
    new Headers(init.headers).get('Authorization') ?? '';
  let lastBearer = '';
  const api = createIdentityApi(async (path, init) => {
    const url = String(path);
    if (url === '/api/auth/login')
      return Response.json(access(`sid-${++logins}`, `t${logins}`, 'user-1'));
    if (url === '/api/auth/refresh') {
      const answer = refresh;
      if (!answer) return new Response(null, { status: 503 });
      await answer;
      return Response.json(access(`sid-${logins}`, `r${++renewals}`, 'user-1'));
    }
    if (init && rejected.has(bearer(init))) {
      return new Response(null, { status: 401 });
    }
    if (url === '/api/auth/logout') return new Response(null, { status: 204 });
    lastBearer = init ? bearer(init) : '';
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
    rejectToken: () => rejected.add(lastBearer),
    refreshWith(answer: Promise<void> | null) {
      refresh = answer;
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

const turns = async () => {
  for (let i = 0; i < 5; i++)
    await new Promise((resolve) => setTimeout(resolve, 0));
};

test('a read waits for the check of its session, and a write is refused', async () => {
  const user = await signedIn();
  const request = createAccountRequest(user.session, user.account().session);
  let release!: () => void;
  user.refreshWith(new Promise<void>((resolve) => (release = resolve)));
  user.rejectToken();
  void user.session.recheck();
  await turns();
  assert.equal(user.session.snapshot().kind, 'checking');

  const read = request('/api/item');
  await assert.rejects(
    request('/api/item', { method: 'POST' }),
    (error: IdentityError) => error.code === 'session_check_interrupted',
  );
  await turns();
  assert.deepEqual(user.sent, []);
  release();
  assert.equal((await read).status, 200);
  assert.deepEqual(user.sent, ['GET /api/item']);
});

test('a read that waits ends at once with its session or its caller', async () => {
  for (const end of ['logout', 'abort'] as const) {
    const user = await signedIn();
    const request = createAccountRequest(user.session, user.account().session);
    user.refreshWith(new Promise<void>(() => {}));
    user.rejectToken();
    void user.session.recheck();
    await turns();
    const caller = new AbortController();
    const read = request('/api/item', { signal: caller.signal });
    if (end === 'abort') caller.abort();
    else void user.session.logout().catch(() => {});
    await assert.rejects(read, (error: Error) =>
      end === 'abort' ? error.name === 'AbortError' : invalid(error),
    );
    assert.deepEqual(user.sent, []);
    user.session.dispose();
  }
});

test('a read that a failed renewal stopped is sent when the session is back', async () => {
  const user = await signedIn();
  const request = createAccountRequest(user.session, user.account().session);
  user.rejectToken();
  const read = request('/api/item');
  await turns();
  assert.equal(user.session.snapshot().kind, 'error');
  user.refreshWith(Promise.resolve());
  await user.session.restore();
  assert.equal((await read).status, 200);
  assert.deepEqual(user.sent, ['GET /api/item']);
});

test('the session check goes on after its only caller has left', async () => {
  for (const method of ['GET', 'POST']) {
    const user = await signedIn();
    const { session } = user.account();
    const request = createAccountRequest(user.session, session);
    let release!: () => void;
    user.refreshWith(new Promise<void>((resolve) => (release = resolve)));
    user.rejectToken();
    const caller = new AbortController();
    const result = request('/api/item', { method, signal: caller.signal });
    await turns();
    caller.abort();
    await assert.rejects(result, { name: 'AbortError' });
    assert.equal(user.session.snapshot().kind, 'loading');
    release();
    await turns();
    assert.equal(user.account().session, session);
    assert.deepEqual(user.sent, []);
  }
});

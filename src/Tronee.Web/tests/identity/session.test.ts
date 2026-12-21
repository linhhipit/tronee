import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  createIdentityApi,
  IdentityError,
} from '../../src/features/identity/identityApi.ts';
import { createAccountSession } from '../../src/features/identity/session.ts';
import { browserSessionLock } from '../../src/features/identity/sessionLock.ts';

const input = {
  email: 'fixture@example.invalid',
  password: ['synthetic', 'session'].join('-'),
};
const profile = { ...input, id: 'account-test', displayName: 'Người thuê thử' };
const workspaces = {
  allowedWorkspaces: ['tenant', 'landlord'],
  adminPermissions: [],
  requiresAdminMfa: false,
};

function access(sid: string, revision: string) {
  const claims = Buffer.from(JSON.stringify({ sid })).toString('base64url');
  return {
    accessToken: ['fixture', claims, revision].join('.'),
    expiresAt: new Date(Date.now() + 60_000).toISOString(),
  };
}

function fixture(
  handler: (
    path: string,
    options?: RequestInit,
  ) => Response | Promise<Response>,
) {
  const api = createIdentityApi(async (path, options) => {
    if (path === '/api/auth/me') {
      return Response.json({
        id: profile.id,
        email: profile.email,
        displayName: profile.displayName,
      });
    }
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    return handler(String(path), options);
  });
  const session = createAccountSession(api, (operation) => operation());
  return session;
}

test('two protected 401s share one refresh and retry each read once', async () => {
  let refreshes = 0;
  let reads = 0;
  const session = fixture((path, options) => {
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated'));
    }
    reads++;
    return new Headers(options?.headers)
      .get('Authorization')
      ?.endsWith('.rotated')
      ? Response.json({ ok: true })
      : new Response(null, { status: 401 });
  });

  await session.login(input);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');
  const responses = await Promise.all([
    session.request(active.account.key, '/api/protected'),
    session.request(active.account.key, '/api/protected'),
  ]);
  assert.deepEqual(
    responses.map(({ status }) => status),
    [200, 200],
  );
  assert.equal(refreshes, 1);
  assert.equal(reads, 4);
});

test('a cookie rotated by another login cannot replay a request in that session', async () => {
  let reads = 0;
  const session = fixture((path) => {
    if (path === '/api/auth/refresh')
      return Response.json(access('session-b', 'changed'));
    reads++;
    return new Response(null, { status: 401 });
  });

  await session.login(input);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');
  await assert.rejects(session.request(active.account.key, '/api/protected'), {
    code: 'session_invalid',
  });
  assert.equal(session.snapshot().kind, 'expired');
  assert.equal(reads, 1);
});

test('a second unauthorized result stops at one replay and clears the account', async () => {
  let reads = 0;
  const session = fixture((path) => {
    if (path === '/api/auth/refresh')
      return Response.json(access('session-a', 'rotated'));
    reads++;
    return new Response(null, { status: 401 });
  });
  await session.login(input);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');
  await assert.rejects(session.request(active.account.key, '/api/protected'), {
    code: 'session_invalid',
  });
  await assert.rejects(session.request(active.account.key, '/api/protected'), {
    code: 'session_invalid',
  });
  assert.equal(reads, 2);
  assert.equal(session.snapshot().kind, 'expired');
});

test('logout invalidates an earlier protected response before it can enter view state', async () => {
  let release: ((response: Response) => void) | undefined;
  const session = fixture((path) => {
    if (path === '/api/auth/logout') return new Response(null, { status: 204 });
    return new Promise((resolve) => {
      release = resolve;
    });
  });
  await session.login(input);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');
  const pending = session.request(active.account.key, '/api/protected');
  await session.logout();
  release?.(Response.json({ private: 'synthetic' }));
  await assert.rejects(pending, { code: 'session_invalid' });
  assert.deepEqual(session.snapshot(), { kind: 'guest' });
});

test('session writes fail closed if Web Locks and IndexedDB are unavailable', async () => {
  const lock = browserSessionLock(null, null);
  let called = false;
  await assert.rejects(
    lock(async () => {
      called = true;
    }),
    (error) =>
      error instanceof IdentityError &&
      error.code === 'session_lock_unavailable',
  );
  assert.equal(called, false);
});

test('rejects logout from a stale tab before sending a write for the replacement cookie', async () => {
  let revision = 'before';
  let logouts = 0;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/me') {
      return Response.json({
        id: profile.id,
        email: profile.email,
        displayName: profile.displayName,
      });
    }
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (path === '/api/auth/logout') logouts++;
    return new Response(null, { status: 204 });
  });
  const session = createAccountSession(
    api,
    (operation) => operation(),
    () => {},
    () => revision,
  );
  await session.login(input);
  revision = 'new-login';
  await assert.rejects(session.logout(), { code: 'session_invalid' });
  assert.equal(logouts, 0);
  assert.equal(session.snapshot().kind, 'expired');
});

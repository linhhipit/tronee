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

test('logout hides account, blocks access token, and notifies other tabs before a slow revocation', async () => {
  let finish: (response: Response) => void = () => {};
  const slow = new Promise<Response>((resolve) => {
    finish = resolve;
  });
  let logouts = 0;
  let refreshes = 0;
  let revision = 'rev-0';
  let seq = 0;
  const peers: Array<() => void> = [];
  const makeSession = () => {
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
      if (path === '/api/auth/refresh') {
        refreshes++;
        return Response.json(access('session-a', 'rotated'));
      }
      if (path === '/api/auth/logout') {
        logouts++;
        return slow;
      }
      return new Response(null, { status: 200 });
    });
    const current = createAccountSession(
      api,
      (operation) => operation(),
      () => {
        revision = 'rev-' + ++seq;
        for (const notify of peers) notify();
      },
      () => revision,
    );
    return current;
  };

  const tab1 = makeSession();
  const tab2 = makeSession();
  peers.push(() => tab2.otherTabChanged());
  await tab1.login(input);
  await tab2.restore();
  const active1 = tab1.snapshot();
  const active2 = tab2.snapshot();
  assert.equal(active1.kind, 'active');
  assert.equal(active2.kind, 'active');
  refreshes = 0;

  const firstLogout = tab1.logout();
  const duplicateLogout = tab1.logout();
  try {
    assert.equal(tab1.snapshot().kind, 'signing-out');
    assert.equal(tab2.snapshot().kind, 'expired');
    await assert.rejects(tab1.request(active1.account.key, '/api/protected'), {
      code: 'session_invalid',
    });
    await assert.rejects(tab2.request(active2.account.key, '/api/protected'), {
      code: 'session_invalid',
    });
    await tab1.restore();
    assert.equal(refreshes, 0);
    assert.equal(tab1.snapshot().kind, 'signing-out');
  } finally {
    finish(new Response(null, { status: 204 }));
    await Promise.all([firstLogout, duplicateLogout]);
  }
  assert.equal(logouts, 1);
  assert.equal(tab1.snapshot().kind, 'guest');
});

test('offline logout clears local state, blocks restore, and lets retry revoke the server session', async () => {
  let logouts = 0;
  let refreshes = 0;
  let notified = 0;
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
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated'));
    }
    if (path === '/api/auth/logout') {
      if (++logouts === 1) throw new TypeError('Synthetic network offline');
      return new Response(null, { status: 204 });
    }
    return new Response(null, { status: 200 });
  });
  const session = createAccountSession(
    api,
    (operation) => operation(),
    () => {
      notified++;
    },
  );
  await session.login(input);
  notified = 0;
  const active = session.snapshot();
  assert.equal(active.kind, 'active');

  await assert.rejects(session.logout(), TypeError);
  assert.equal(notified, 1);
  assert.equal(session.snapshot().kind, 'logout-error');
  await assert.rejects(session.request(active.account.key, '/api/protected'), {
    code: 'session_invalid',
  });
  await session.restore();
  assert.equal(refreshes, 0);
  assert.equal(session.snapshot().kind, 'logout-error');

  await session.logout();
  assert.equal(logouts, 2);
  assert.equal(session.snapshot().kind, 'guest');
});

test('failed server revocation aborts retry if another tab replaces the cookie', async () => {
  let logouts = 0;
  let revision = 'rev-0';
  let seq = 0;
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
    if (path === '/api/auth/logout') {
      logouts++;
      return new Response(null, { status: 503 });
    }
    return new Response(null, { status: 200 });
  });
  const session = createAccountSession(
    api,
    (operation) => operation(),
    () => {
      revision = 'rev-' + ++seq;
    },
    () => revision,
  );
  await session.login(input);
  await assert.rejects(session.logout(), { status: 503 });
  assert.equal(logouts, 1);
  assert.equal(session.snapshot().kind, 'logout-error');

  revision = 'other-tab-login';
  await assert.rejects(session.logout(), { code: 'session_invalid' });
  assert.equal(logouts, 1);
  assert.equal(session.snapshot().kind, 'expired');
});

test('logout clears local state and hides account even when session lock is unavailable', async () => {
  let failLock = false;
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
    if (path === '/api/auth/logout') {
      logouts++;
      return new Response(null, { status: 204 });
    }
    return new Response(null, { status: 200 });
  });
  const session = createAccountSession(api, async (operation) => {
    if (failLock) throw new IdentityError(503, 'session_lock_unavailable');
    return operation();
  });
  await session.login(input);
  const active = session.snapshot();
  assert.equal(active.kind, 'active');

  failLock = true;
  await assert.rejects(session.logout(), { code: 'session_lock_unavailable' });
  assert.equal(logouts, 0);
  assert.equal(session.snapshot().kind, 'logout-error');
  await assert.rejects(session.request(active.account.key, '/api/protected'), {
    code: 'session_invalid',
  });
  await session.restore();
  assert.equal(session.snapshot().kind, 'logout-error');

  failLock = false;
  await session.logout();
  assert.equal(logouts, 1);
  assert.equal(session.snapshot().kind, 'guest');
});

test('retrying a profile read refreshes an expired access token instead of falling back to guest', async (t) => {
  let now = Date.now();
  t.mock.method(Date, 'now', () => now);
  let firstProfile = true;
  let refreshes = 0;
  let usedExpiredToken = false;
  const api = createIdentityApi(async (path, options) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated'));
    }
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (firstProfile) {
      firstProfile = false;
      return new Response(null, { status: 503 });
    }
    if (
      new Headers(options?.headers).get('Authorization')?.endsWith('.initial')
    ) {
      usedExpiredToken = true;
      return new Response(null, { status: 401 });
    }
    return Response.json({
      id: profile.id,
      email: profile.email,
      displayName: profile.displayName,
    });
  });
  const session = createAccountSession(api, (operation) => operation());
  await assert.rejects(session.login(input), { status: 503 });
  assert.equal(session.snapshot().kind, 'error');

  now += 61_000;
  await session.restore();
  assert.equal(usedExpiredToken, false);
  assert.equal(refreshes, 1);
  assert.equal(session.snapshot().kind, 'active');
});

test('profile read 401 on an unexpired token refreshes once and retries before concluding', async () => {
  let refreshes = 0;
  const api = createIdentityApi(async (path, options) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated'));
    }
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (
      new Headers(options?.headers).get('Authorization')?.endsWith('.initial')
    ) {
      return new Response(null, { status: 401 });
    }
    return Response.json({
      id: profile.id,
      email: profile.email,
      displayName: profile.displayName,
    });
  });
  const session = createAccountSession(api, (operation) => operation());
  await session.login(input);
  assert.equal(refreshes, 1);
  assert.equal(session.snapshot().kind, 'active');
});

test('profile read stops after one refresh when retry also returns 401', async () => {
  let refreshes = 0;
  let profileReads = 0;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated'));
    }
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    profileReads++;
    return new Response(null, { status: 401 });
  });
  const session = createAccountSession(api, (operation) => operation());
  await assert.rejects(session.login(input), { status: 401 });
  assert.equal(refreshes, 1);
  assert.equal(profileReads, 2);
  assert.equal(session.snapshot().kind, 'expired');
});

test('retrying a profile read rejects when refresh rotates to a different session id', async (t) => {
  let now = Date.now();
  t.mock.method(Date, 'now', () => now);
  let firstProfile = true;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/refresh')
      return Response.json(access('session-b', 'other'));
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (firstProfile) {
      firstProfile = false;
      return new Response(null, { status: 503 });
    }
    return Response.json({
      id: profile.id,
      email: profile.email,
      displayName: profile.displayName,
    });
  });
  const session = createAccountSession(api, (operation) => operation());
  await assert.rejects(session.login(input), { status: 503 });
  assert.equal(session.snapshot().kind, 'error');

  now += 61_000;
  await session.restore();
  assert.equal(session.snapshot().kind, 'expired');
});

test('explicit login recovers cleanly from logout-error without calling refresh', async () => {
  let refreshes = 0;
  const session = fixture((path) => {
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated'));
    }
    if (path === '/api/auth/logout') {
      throw new TypeError('Synthetic network offline');
    }
    return new Response(null, { status: 200 });
  });
  await session.login(input);
  await assert.rejects(session.logout(), TypeError);
  assert.equal(session.snapshot().kind, 'logout-error');

  await session.login(input);
  assert.equal(refreshes, 0);
  assert.equal(session.snapshot().kind, 'active');
});

test('retrying a profile read after 503 refreshes once on 401 before concluding', async () => {
  let attempts = 0;
  let refreshes = 0;
  const api = createIdentityApi(async (path, options) => {
    if (path === '/api/auth/login')
      return Response.json(access('session-a', 'initial'));
    if (path === '/api/auth/refresh') {
      refreshes++;
      return Response.json(access('session-a', 'rotated'));
    }
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    attempts++;
    if (attempts === 1) return new Response(null, { status: 503 });
    if (
      new Headers(options?.headers).get('Authorization')?.endsWith('.initial')
    ) {
      return new Response(null, { status: 401 });
    }
    return Response.json({
      id: profile.id,
      email: profile.email,
      displayName: profile.displayName,
    });
  });
  const session = createAccountSession(api, (operation) => operation());
  await assert.rejects(session.login(input), { status: 503 });
  assert.equal(session.snapshot().kind, 'error');

  await session.restore();
  assert.equal(refreshes, 1);
  assert.equal(session.snapshot().kind, 'active');
});

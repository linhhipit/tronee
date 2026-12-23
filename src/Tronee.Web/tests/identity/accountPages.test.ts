import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import {
  act,
  createElement,
  Fragment,
  StrictMode,
  type ReactNode,
} from 'react';
import { createRoot } from 'react-dom/client';
import {
  createMemoryRouter,
  MemoryRouter,
  Route,
  RouterProvider,
  Routes,
} from 'react-router';
import {
  createIdentityApi,
  IdentityError,
} from '../../src/features/identity/identityApi.ts';
import {
  createAccountSession,
  type AccountSession,
} from '../../src/features/identity/session.ts';
import { FakeElement, findButton, installDom, loadTsx } from './dom.ts';

function access(sid: string, token: string, sub = 'user-1') {
  const claims = Buffer.from(JSON.stringify({ sid, sub })).toString(
    'base64url',
  );
  return {
    accessToken: ['fixture', claims, token].join('.'),
    expiresAt: new Date(Date.now() + 60_000).toISOString(),
  };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((res) => {
    resolve = res;
  });
  return { promise, resolve };
}

let uiLoader:
  | Promise<{
      AccountPage: (props: {
        switching?: boolean;
        onSignedOut?: () => void;
      }) => ReactNode;
      LoginPage: () => ReactNode;
      RegisterPage: () => ReactNode;
      VerifyEmailPage: () => ReactNode;
      AccountSessionProvider: (props: {
        enabled?: boolean;
        api?: ReturnType<typeof createIdentityApi>;
        lock?: <T>(op: () => Promise<T>) => Promise<T>;
        children?: ReactNode;
      }) => ReactNode;
      AccountSessionScope: (props: {
        session: AccountSession;
        children?: ReactNode;
      }) => ReactNode;
    }>
  | undefined;

function loadUi() {
  if (!uiLoader) {
    loadTsx();
    uiLoader = Promise.all([
      import('../../src/features/identity/AccountPages.tsx'),
      import('../../src/features/identity/AccountSession.tsx'),
    ]).then(([pages, sessionUi]) => ({
      AccountPage: pages.AccountPage as unknown as (props: {
        switching?: boolean;
        onSignedOut?: () => void;
      }) => ReactNode,
      LoginPage: pages.LoginPage as unknown as () => ReactNode,
      RegisterPage: pages.RegisterPage as unknown as () => ReactNode,
      VerifyEmailPage: pages.VerifyEmailPage as unknown as () => ReactNode,
      AccountSessionProvider:
        sessionUi.AccountSessionProvider as unknown as (props: {
          enabled?: boolean;
          api?: ReturnType<typeof createIdentityApi>;
          lock?: <T>(op: () => Promise<T>) => Promise<T>;
          children?: ReactNode;
        }) => ReactNode,
      AccountSessionScope: sessionUi.AccountSessionScope as unknown as (props: {
        session: AccountSession;
        children?: ReactNode;
      }) => ReactNode,
    }));
  }
  return uiLoader;
}

async function flushUi() {
  await act(async () => {
    for (let i = 0; i < 12; i++) await Promise.resolve();
  });
}

const credentials = {
  email: 'synth@example.invalid',
  password: ['synthetic', 'account'].join('-'),
};
const profileA = {
  id: 'synth-user-a',
  email: 'synth-a@example.invalid',
  displayName: 'Nguyễn Minh Thử',
};
const profileB = {
  id: 'synth-user-b',
  email: 'synth-b@example.invalid',
  displayName: 'Trần Bảo An',
};
const workspaces = {
  allowedWorkspaces: ['tenant'],
  adminPermissions: [],
  requiresAdminMfa: false,
};

test('mounted React: AccountSessionProvider enabled true -> false -> true keeps consumer subscribed so 401 hides profile', async (t) => {
  const { container } = installDom(t);
  const { AccountPage, AccountSessionProvider } = await loadUi();
  let revoked = false;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/refresh') {
      if (revoked) return new Response(null, { status: 401 });
      return Response.json(access('sid-a', 't1', profileA.id));
    }
    if (revoked) return new Response(null, { status: 401 });
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    return new Response(null, { status: 401 });
  });

  function Tree({ enabled }: { enabled: boolean }) {
    return createElement(
      AccountSessionProvider,
      { enabled, api, lock: (op) => op() },
      createElement(
        MemoryRouter,
        { initialEntries: ['/tai-khoan'] },
        createElement(
          Routes,
          null,
          createElement(Route, {
            path: '/tai-khoan',
            element: createElement(AccountPage, {}),
          }),
          createElement(Route, {
            path: '/dang-nhap',
            element: createElement('p', null, 'LOGIN-ROUTE'),
          }),
        ),
      ),
    );
  }

  const root = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root.render(createElement(Tree, { enabled: true }));
    });
    await flushUi();
    assert.ok(container.textContent.includes(profileA.displayName));

    await act(async () => {
      root.render(createElement(Tree, { enabled: false }));
    });
    await flushUi();

    revoked = true;
    await act(async () => {
      root.render(createElement(Tree, { enabled: true }));
    });
    await flushUi();

    assert.equal(container.textContent.includes(profileA.displayName), false);
    assert.equal(container.textContent.includes(profileA.email), false);
  } finally {
    await act(async () => {
      root.unmount();
    });
  }
});

test('Finding 7 (mounted React with createMemoryRouter): logout performs strictly ONE location transition even when mutex release is delayed', async (t) => {
  const { container } = installDom(t);
  const { AccountPage, AccountSessionScope } = await loadUi();

  const holdLockRelease = deferred<void>();
  let delayLogoutLock = false;
  let resolveLogout!: (response: Response) => void;
  let logoutCalls = 0;

  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('sid-a', 't1', profileA.id));
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (path === '/api/auth/logout') {
      logoutCalls++;
      return await new Promise<Response>((resolve) => {
        resolveLogout = resolve;
      });
    }
    return new Response(null, { status: 401 });
  });

  const session = createAccountSession(api, async (op) => {
    const result = await op();
    if (delayLogoutLock) {
      await holdLockRelease.promise;
    }
    return result;
  });
  await session.login(credentials);

  let signedOutCalls = 0;
  const router = createMemoryRouter(
    [
      {
        path: '/tai-khoan',
        element: createElement(AccountPage, {
          onSignedOut: () => {
            signedOutCalls++;
          },
        }),
      },
      {
        path: '/dang-nhap',
        element: createElement('p', null, 'LOGIN-PAGE'),
      },
      {
        path: '/',
        element: createElement('p', null, 'HOME-SIGNED-OUT'),
      },
    ],
    { initialEntries: ['/tai-khoan'] },
  );

  const transitions: Array<{ action: string; pathname: string }> = [];
  let prevKey = router.state.location.key;
  const unsub = router.subscribe((state) => {
    if (state.location.key !== prevKey) {
      prevKey = state.location.key;
      transitions.push({
        action: state.historyAction,
        pathname: state.location.pathname,
      });
    }
  });

  const root = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root.render(
        createElement(
          AccountSessionScope,
          { session },
          createElement(RouterProvider, { router }),
        ),
      );
    });
    await flushUi();

    delayLogoutLock = true;
    await act(async () => {
      findButton(container, 'Đăng xuất')!.click();
    });
    await flushUi();
    assert.equal(session.snapshot().kind, 'signing-out');
    assert.equal(findButton(container, 'Thử lại thu hồi'), null);

    // Resolve HTTP 204 while mutex release (IndexedDB transaction.oncomplete) is still held.
    await act(async () => {
      const concurrent = session.logout();
      resolveLogout(new Response(null, { status: 204 }));
      for (let i = 0; i < 8; i++) await Promise.resolve();
      // Still zero premature redirects to /dang-nhap while lock release is pending!
      assert.equal(transitions.length, 0);
      holdLockRelease.resolve();
      await concurrent;
      for (let i = 0; i < 12; i++) await Promise.resolve();
    });

    assert.equal(logoutCalls, 1);
    assert.equal(signedOutCalls, 1);
    assert.equal(transitions.length, 1);
    assert.equal(transitions[0]?.pathname, '/');
    assert.equal(transitions[0]?.action, 'REPLACE');
    assert.ok(container.textContent.includes('HOME-SIGNED-OUT'));
  } finally {
    unsub();
    await act(async () => {
      root.unmount();
    });
    session.dispose();
  }
});

test('Finding 8 (mounted React): LoginPage renders checking status and error recovery with retry button when restore fails with valid cookie', async (t) => {
  const { container } = installDom(t);
  const { LoginPage, AccountSessionProvider, AccountSessionScope } =
    await loadUi();

  // 8a: Startup restore fails with 503 while cookie is valid -> LoginPage shows error alert + "Thử lại phiên".
  let online = false;
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/refresh') {
      if (!online) return new Response(null, { status: 503 });
      return Response.json(access('sid-ok', 't1', profileA.id));
    }
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    return new Response(null, { status: 401 });
  });

  const root = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root.render(
        createElement(
          AccountSessionProvider,
          { enabled: true, api, lock: (op) => op() },
          createElement(
            MemoryRouter,
            { initialEntries: ['/dang-nhap'] },
            createElement(
              Routes,
              null,
              createElement(Route, {
                path: '/dang-nhap',
                element: createElement(LoginPage),
              }),
              createElement(Route, {
                path: '/',
                element: createElement('p', null, 'HOME-ACTIVE'),
              }),
            ),
          ),
        ),
      );
    });
    await flushUi();

    // Error alert AND retry button MUST appear on LoginPage!
    assert.ok(container.textContent.includes('Chưa thể kết nối với Tronee'));
    const retryBtn = findButton(container, 'Thử lại phiên');
    assert.ok(retryBtn, 'LoginPage must render Thử lại phiên on error');

    // Click "Thử lại phiên" once server is back -> redirects to active home.
    online = true;
    await act(async () => {
      retryBtn.click();
    });
    await flushUi();
    assert.ok(container.textContent.includes('HOME-ACTIVE'));
  } finally {
    await act(async () => {
      root.unmount();
    });
  }

  // 8b: LoginPage explicitly shows "Đang kiểm tra phiên…" during 'checking'.
  const refreshGate = deferred<Response>();
  let stage: 'login' | 'recheck' = 'login';
  const checkApi = createIdentityApi(async (path) => {
    if (path === '/api/auth/login')
      return Response.json(access('sid-c', 't1', profileA.id));
    if (path === '/api/auth/me')
      return stage === 'login'
        ? Response.json(profileA)
        : new Response(null, { status: 401 });
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (path === '/api/auth/refresh') return await refreshGate.promise;
    return new Response(null, { status: 401 });
  });
  const checkSession = createAccountSession(checkApi, (op) => op());
  await checkSession.login(credentials);
  stage = 'recheck';
  const recheckP = checkSession.recheck();

  const root2 = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      for (let i = 0; i < 8; i++) await Promise.resolve();
      root2.render(
        createElement(
          AccountSessionScope,
          { session: checkSession },
          createElement(
            MemoryRouter,
            { initialEntries: ['/dang-nhap'] },
            createElement(LoginPage),
          ),
        ),
      );
    });
    await flushUi();
    assert.equal(checkSession.snapshot().kind, 'checking');
    assert.ok(container.textContent.includes('Đang kiểm tra phiên…'));
    await act(async () => {
      refreshGate.resolve(new Response(null, { status: 401 }));
      await recheckP;
    });
  } finally {
    await act(async () => {
      root2.unmount();
    });
    checkSession.dispose();
  }
});

test('mounted React: unexpected 2xx never completes, server 409 session_superseded stays an unfinished logout without revoking B, and empty cookie jar opens as guest', async (t) => {
  const { container } = installDom(t);
  const {
    AccountPage,
    LoginPage,
    AccountSessionProvider,
    AccountSessionScope,
  } = await loadUi();

  // Empty cookie jar opens as guest (LoginPage shows no expired banner).
  const emptyApi = createIdentityApi(async () =>
    Response.json({ code: 'session_invalid' }, { status: 401 }),
  );
  const root1 = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root1.render(
        createElement(
          AccountSessionProvider,
          { enabled: true, api: emptyApi, lock: (op) => op() },
          createElement(
            MemoryRouter,
            { initialEntries: ['/dang-nhap'] },
            createElement(LoginPage),
          ),
        ),
      );
    });
    await flushUi();
    assert.equal(
      container.textContent.includes('Tiếp tục với phiên hiện tại'),
      false,
    );
    assert.equal(
      container.textContent.includes('Phiên của bạn đã kết thúc'),
      false,
    );
  } finally {
    await act(async () => {
      root1.unmount();
    });
  }

  // Server-checked 409 session_superseded flow on mounted AccountPage.
  let logoutMode: '200' | '202' | '409' = '200';
  let serverUser: 'a' | 'b' = 'a';
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') {
      return Response.json(
        access(
          serverUser === 'a' ? 'sid-a' : 'sid-b',
          't1',
          serverUser === 'a' ? profileA.id : profileB.id,
        ),
      );
    }
    if (path === '/api/auth/refresh') {
      return Response.json(
        access(
          serverUser === 'a' ? 'sid-a' : 'sid-b',
          't2',
          serverUser === 'a' ? profileA.id : profileB.id,
        ),
      );
    }
    if (path === '/api/auth/me')
      return Response.json(serverUser === 'a' ? profileA : profileB);
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    if (path === '/api/auth/logout') {
      if (logoutMode === '409') {
        return Response.json({ code: 'session_superseded' }, { status: 409 });
      }
      return new Response(null, { status: Number(logoutMode) });
    }
    return new Response(null, { status: 401 });
  });

  const sessionA = createAccountSession(api, (op) => op());
  await sessionA.login(credentials);

  let signedOutCalls = 0;
  const root2 = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root2.render(
        createElement(
          AccountSessionScope,
          { session: sessionA },
          createElement(
            MemoryRouter,
            { initialEntries: ['/tai-khoan'] },
            createElement(AccountPage, {
              onSignedOut: () => {
                signedOutCalls++;
              },
            }),
          ),
        ),
      );
    });
    await flushUi();
    assert.ok(container.textContent.includes(profileA.displayName));

    await act(async () => {
      findButton(container, 'Đăng xuất')!.click();
    });
    await flushUi();
    assert.equal(sessionA.snapshot().kind, 'logout-error');
    assert.equal(container.textContent.includes(profileA.displayName), false);
    assert.equal(signedOutCalls, 0);

    logoutMode = '202';
    await act(async () => {
      findButton(container, 'Thử lại thu hồi')!.click();
    });
    await flushUi();
    assert.equal(sessionA.snapshot().kind, 'logout-error');
    assert.equal(signedOutCalls, 0);

    // Server now holds session B and returns 409 session_superseded for A's retry!
    serverUser = 'b';
    logoutMode = '409';
    await act(async () => {
      findButton(container, 'Thử lại thu hồi')!.click();
    });
    await flushUi();
    assert.equal(signedOutCalls, 0);
    assert.equal(sessionA.snapshot().kind, 'logout-error');
    // The server did not revoke A, so the page must not say that it ended.
    assert.equal(
      container.textContent.includes('Phiên của bạn đã kết thúc'),
      false,
    );
    assert.equal(container.textContent.includes('đã được đóng'), false);
    assert.ok(container.textContent.includes('Chưa đăng xuất xong'));
    assert.ok(findButton(container, 'Thử lại thu hồi'));
    const continueBtn = findButton(container, 'Tiếp tục phiên');
    assert.ok(continueBtn);

    await act(async () => {
      continueBtn.click();
    });
    await flushUi();
    assert.equal(sessionA.snapshot().kind, 'active');
    assert.ok(container.textContent.includes(profileB.displayName));
  } finally {
    await act(async () => {
      root2.unmount();
    });
    sessionA.dispose();
  }
});

test('mounted React: LoginPage explains its locked button while the first restore runs', async (t) => {
  const { container } = installDom(t);
  const { LoginPage, AccountSessionProvider } = await loadUi();
  const gate = deferred<Response>();
  const api = createIdentityApi(async () => await gate.promise);
  const root = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root.render(
        createElement(
          AccountSessionProvider,
          { api, lock: (op) => op() },
          createElement(MemoryRouter, null, createElement(LoginPage)),
        ),
      );
    });
    assert.equal(findButton(container, 'Đăng nhập')?.disabled, true);
    assert.ok(container.textContent.includes('Đang kiểm tra phiên…'));
    await act(async () => {
      gate.resolve(new Response(null, { status: 401 }));
    });
    await flushUi();
    assert.equal(findButton(container, 'Đăng nhập')?.disabled, false);
    assert.equal(container.textContent.includes('Đang kiểm tra phiên…'), false);
  } finally {
    await act(async () => {
      root.unmount();
    });
  }
});

test('mounted React: a page the user has left does not navigate when its action settles', async (t) => {
  const { container } = installDom(t);
  const { AccountPage, LoginPage, RegisterPage, AccountSessionScope } =
    await loadUi();
  const savedFormData = globalThis.FormData;
  t.after(() => {
    globalThis.FormData = savedFormData;
  });
  globalThis.FormData = class {
    get(name: string) {
      return name === 'email' ? credentials.email : credentials.password;
    }
  } as unknown as typeof FormData;
  for (const [action, page, start, stay] of [
    ['login', LoginPage, '/dang-nhap', false],
    ['login', LoginPage, '/dang-nhap', true],
    ['register', RegisterPage, '/dang-ky', false],
    ['register', RegisterPage, '/dang-ky', true],
    ['logout', AccountPage, '/tai-khoan', false],
  ] as const) {
    const gate = deferred<Response>();
    let hold = false;
    const api = createIdentityApi(async (path) => {
      if (hold && path === `/api/auth/${action}`) return await gate.promise;
      if (path === '/api/auth/login')
        return Response.json(access('sid-a', 't1', profileA.id));
      if (path === '/api/auth/me') return Response.json(profileA);
      if (path === '/api/auth/workspaces') return Response.json(workspaces);
      return new Response(null, { status: 401 });
    });
    const session = createAccountSession(api, (op) => op());
    if (action === 'logout') await session.login(credentials);
    else await session.restore();
    hold = true;
    const router = createMemoryRouter(
      [
        { path: start, element: createElement(page as () => ReactNode) },
        { path: '*', element: createElement('p', null, 'OTHER-PAGE') },
      ],
      { initialEntries: [start] },
    );
    const root = createRoot(container as unknown as HTMLElement);
    try {
      await act(async () => {
        root.render(
          createElement(
            AccountSessionScope,
            { session },
            createElement(RouterProvider, { router }),
          ),
        );
      });
      await flushUi();
      await act(async () => {
        if (action === 'logout') findButton(container, 'Đăng xuất')!.click();
        else {
          const form = container.querySelectorAll('form')[0]!;
          Object.assign(form, { querySelector: () => null });
          form.dispatchEvent(
            new Event('submit', { bubbles: true, cancelable: true }),
          );
        }
      });
      await flushUi();
      if (!stay) {
        await act(async () => {
          await router.navigate('/tim-phong');
        });
      }
      await act(async () => {
        gate.resolve(
          action === 'login'
            ? Response.json(access('sid-a', 't1', profileA.id))
            : new Response(null, { status: action === 'logout' ? 204 : 202 }),
        );
      });
      await flushUi();
      assert.equal(
        router.state.location.pathname,
        !stay ? '/tim-phong' : action === 'login' ? '/' : '/xac-minh-email',
        action,
      );
      assert.equal(
        session.snapshot().kind,
        action === 'login' ? 'active' : 'guest',
      );
    } finally {
      await act(async () => {
        root.unmount();
      });
      session.dispose();
    }
  }
});

test('mounted React: an action from an earlier visit to the same path does not navigate', async (t) => {
  const { container } = installDom(t);
  const { AccountPage, LoginPage, RegisterPage, AccountSessionScope } =
    await loadUi();
  const savedFormData = globalThis.FormData;
  t.after(() => {
    globalThis.FormData = savedFormData;
  });
  globalThis.FormData = class {
    get(name: string) {
      return name === 'email' ? credentials.email : credentials.password;
    }
  } as unknown as typeof FormData;
  const pages = {
    login: [LoginPage, '/dang-nhap', '/'],
    register: [RegisterPage, '/dang-ky', '/xac-minh-email'],
    logout: [AccountPage, '/tai-khoan', '/'],
  } as const;
  // stay: the page is still the same visit. again: a new location on the same
  // path. back: a new location, then back to the first history entry.
  for (const action of ['login', 'register', 'logout'] as const) {
    for (const move of ['stay', 'again', 'back'] as const)
      for (const strict of [false, true]) {
        const label = `${action} ${move}${strict ? ' StrictMode' : ''}`;
        await t.test(label, async () => {
          const [page, start, target] = pages[action];
          const gate = deferred<Response>();
          let hold = false;
          let signedOutCalls = 0;
          const api = createIdentityApi(async (path) => {
            if (hold && path === `/api/auth/${action}`)
              return await gate.promise;
            if (path === '/api/auth/login')
              return Response.json(access('sid-a', 't1', profileA.id));
            if (path === '/api/auth/me') return Response.json(profileA);
            if (path === '/api/auth/workspaces')
              return Response.json(workspaces);
            return new Response(null, { status: 401 });
          });
          const session = createAccountSession(api, (op) => op());
          if (action === 'logout') await session.login(credentials);
          else await session.restore();
          hold = true;
          // An active account makes the login page redirect by itself. Keep the
          // snapshot as guest, so only the callback can leave the page.
          const shown: AccountSession =
            action === 'login'
              ? {
                  ...session,
                  login: async () => {
                    await gate.promise;
                  },
                }
              : session;
          const router = createMemoryRouter(
            [
              {
                path: start,
                element: createElement(
                  page as (props: { onSignedOut?: () => void }) => ReactNode,
                  { onSignedOut: () => signedOutCalls++ },
                ),
              },
              { path: '*', element: createElement('p', null, 'OTHER-PAGE') },
            ],
            { initialEntries: [start] },
          );
          const root = createRoot(container as unknown as HTMLElement);
          try {
            await act(async () => {
              root.render(
                createElement(
                  strict ? StrictMode : Fragment,
                  null,
                  createElement(
                    AccountSessionScope,
                    { session: shown },
                    createElement(RouterProvider, { router }),
                  ),
                ),
              );
            });
            await flushUi();
            await act(async () => {
              if (action === 'logout')
                findButton(container, 'Đăng xuất')!.click();
              else {
                const form = container.querySelectorAll('form')[0]!;
                Object.assign(form, { querySelector: () => null });
                form.dispatchEvent(
                  new Event('submit', { bubbles: true, cancelable: true }),
                );
              }
            });
            await flushUi();
            if (move !== 'stay') {
              await act(async () => {
                await router.navigate(start, { state: { visit: 2 } });
              });
            }
            if (move === 'back') {
              await act(async () => {
                await router.navigate(-1);
              });
            }
            const visits: string[] = [];
            let { key } = router.state.location;
            const unsubscribe = router.subscribe(({ location }) => {
              if (location.key === key) return;
              key = location.key;
              visits.push(location.pathname);
            });
            await act(async () => {
              gate.resolve(
                new Response(null, { status: action === 'logout' ? 204 : 202 }),
              );
            });
            await flushUi();
            unsubscribe();
            if (move === 'stay') assert.deepEqual(visits, [target], label);
            // A guest on the account page is sent to login by the page itself.
            // StrictMode runs the mount effect of <Navigate> twice.
            else if (action === 'logout')
              assert.deepEqual(
                visits,
                strict ? ['/dang-nhap', '/dang-nhap'] : ['/dang-nhap'],
                label,
              );
            else assert.deepEqual(visits, [], label);
            assert.equal(
              signedOutCalls,
              action === 'logout' && move === 'stay' ? 1 : 0,
              label,
            );
            assert.equal(
              Boolean(router.state.location.state?.signedOut),
              action === 'logout' && move === 'stay',
              label,
            );
          } finally {
            await act(async () => {
              root.unmount();
            });
            session.dispose();
          }
        });
      }
  }
});

test('mounted React: a login that settles on a new visit still leaves the login page once', async (t) => {
  const { container } = installDom(t);
  const { LoginPage, AccountSessionScope } = await loadUi();
  const savedFormData = globalThis.FormData;
  t.after(() => {
    globalThis.FormData = savedFormData;
  });
  globalThis.FormData = class {
    get(name: string) {
      return name === 'email' ? credentials.email : credentials.password;
    }
  } as unknown as typeof FormData;
  const gate = deferred<Response>();
  const api = createIdentityApi(async (path) => {
    if (path === '/api/auth/login') return await gate.promise;
    if (path === '/api/auth/me') return Response.json(profileA);
    if (path === '/api/auth/workspaces') return Response.json(workspaces);
    return new Response(null, { status: 401 });
  });
  const session = createAccountSession(api, (op) => op());
  await session.restore();
  const router = createMemoryRouter(
    [
      { path: '/dang-nhap', element: createElement(LoginPage) },
      { path: '*', element: createElement('p', null, 'OTHER-PAGE') },
    ],
    { initialEntries: ['/dang-nhap'] },
  );
  const root = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root.render(
        createElement(
          AccountSessionScope,
          { session },
          createElement(RouterProvider, { router }),
        ),
      );
    });
    await act(async () => {
      const form = container.querySelectorAll('form')[0]!;
      Object.assign(form, { querySelector: () => null });
      form.dispatchEvent(
        new Event('submit', { bubbles: true, cancelable: true }),
      );
    });
    await act(async () => {
      await router.navigate('/dang-nhap');
    });
    const visits: string[] = [];
    let { key } = router.state.location;
    router.subscribe(({ location }) => {
      if (location.key === key) return;
      key = location.key;
      visits.push(location.pathname);
    });
    await act(async () => {
      gate.resolve(Response.json(access('sid-a', 't1', profileA.id)));
    });
    await flushUi();
    assert.equal(session.snapshot().kind, 'active');
    assert.deepEqual(visits, ['/']);
  } finally {
    await act(async () => {
      root.unmount();
    });
    session.dispose();
  }
});

test('mounted React: an error stays with the visit that caused it', async (t) => {
  const { container } = installDom(t);
  const { LoginPage, RegisterPage, VerifyEmailPage, AccountSessionScope } =
    await loadUi();
  const savedFormData = globalThis.FormData;
  t.after(() => {
    globalThis.FormData = savedFormData;
  });
  globalThis.FormData = class {
    get(name: string) {
      return name === 'email' ? credentials.email : credentials.password;
    }
  } as unknown as typeof FormData;
  // The verification page looks for a token in the address.
  Object.defineProperty(globalThis, 'location', {
    configurable: true,
    value: { hash: '', pathname: '/trang' },
  });
  t.after(() => Reflect.deleteProperty(globalThis, 'location'));
  const pages = {
    login: [LoginPage, 0],
    register: [RegisterPage, 0],
    'verify-email': [VerifyEmailPage, 0],
    'resend-verification': [VerifyEmailPage, 1],
  } as const;
  const start = '/trang';
  for (const action of Object.keys(pages) as (keyof typeof pages)[]) {
    // late: the error arrives on the new visit. shown: it was on screen before.
    for (const when of ['late', 'shown'] as const) {
      for (const move of ['stay', 'again', 'back'] as const) {
        const label = `${action} ${when} ${move}`;
        await t.test(label, async () => {
          const [page, index] = pages[action];
          const answers: ReturnType<typeof deferred<Response>>[] = [];
          const api = createIdentityApi(async (path) => {
            if (path !== `/api/auth/${action}`)
              return new Response(null, { status: 401 });
            const answer = deferred<Response>();
            answers.push(answer);
            return await answer.promise;
          });
          const session = createAccountSession(api, (op) => op());
          await session.restore();
          const router = createMemoryRouter(
            [{ path: start, element: createElement(page) }],
            { initialEntries: [start] },
          );
          const root = createRoot(container as unknown as HTMLElement);
          const submit = async () => {
            await act(async () => {
              const form = container.querySelectorAll('form')[index]!;
              Object.assign(form, { querySelector: () => null });
              form.dispatchEvent(
                new Event('submit', { bubbles: true, cancelable: true }),
              );
            });
            await flushUi();
          };
          const fail = async () => {
            await act(async () => {
              answers.at(-1)!.resolve(new Response(null, { status: 503 }));
            });
            await flushUi();
          };
          const alerts = () =>
            container
              .querySelectorAll('p')
              .filter((p) => p.getAttribute('role') === 'alert')
              .map((p) => p.textContent);
          const message = [
            'Chưa thể kết nối với Tronee. Hãy kiểm tra kết nối rồi thử lại.',
          ];
          try {
            await act(async () => {
              root.render(
                createElement(
                  AccountSessionScope,
                  { session },
                  createElement(RouterProvider, { router }),
                ),
              );
            });
            await flushUi();
            await submit();
            assert.equal(answers.length, 1);
            if (when === 'shown') {
              await fail();
              assert.deepEqual(alerts(), message);
            }
            if (move !== 'stay')
              await act(async () => {
                await router.navigate(start, { state: { visit: 2 } });
              });
            if (move === 'back')
              await act(async () => {
                await router.navigate(-1);
              });
            if (when === 'late') {
              // The first action still runs, so a second submit does nothing.
              await submit();
              assert.equal(answers.length, 1);
              await fail();
            }
            assert.deepEqual(alerts(), move === 'stay' ? message : []);
            // The visit on screen can act again, and shows its own error.
            await submit();
            assert.equal(answers.length, 2);
            assert.deepEqual(alerts(), []);
            await fail();
            assert.deepEqual(alerts(), message);
          } finally {
            await act(async () => {
              root.unmount();
            });
            session.dispose();
          }
        });
      }
    }
  }
});

test('an interrupted session check is not shown as a lost connection', async (t) => {
  const { container } = installDom(t);
  const { LoginPage, AccountSessionScope } = await loadUi();
  const state = {
    kind: 'error',
    error: new IdentityError(503, 'session_check_interrupted'),
  };
  const session = {
    subscribe: () => () => {},
    snapshot: () => state,
  } as unknown as AccountSession;
  const root = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root.render(
        createElement(
          AccountSessionScope,
          { session },
          createElement(MemoryRouter, null, createElement(LoginPage)),
        ),
      );
    });
    assert.ok(
      container.textContent.includes(
        'Việc kiểm tra phiên bị gián đoạn. Hãy thử lại.',
      ),
    );
    assert.equal(container.textContent.includes('Chưa thể kết nối'), false);
    assert.ok(findButton(container, 'Thử lại phiên'));
  } finally {
    await act(async () => {
      root.unmount();
    });
  }
});

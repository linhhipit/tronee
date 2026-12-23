import assert from 'node:assert/strict';
import type { TestContext } from 'node:test';
import { act, createElement, type ReactNode } from 'react';
import { createRoot } from 'react-dom/client';
import { loadTsx } from './dom.ts';

const lifetimeMs = 600_000;
const checking = 'Đang kiểm tra phiên…';

// The router of the app reads these when its module loads, so they stay.
const url = new URL('http://localhost/');
let historyState: unknown = null;
function visit(state: unknown, _title: string, next?: string | URL | null) {
  historyState = state;
  if (next) url.href = new URL(next, url).href;
}
function createStorage() {
  const values = new Map<string, string>();
  return {
    getItem: (key: string) => values.get(key) ?? null,
    setItem: (key: string, value: string) => void values.set(key, value),
    removeItem: (key: string) => void values.delete(key),
  };
}
for (const [name, value] of Object.entries({
  localStorage: createStorage(),
  sessionStorage: createStorage(),
  location: url,
  history: {
    get state() {
      return historyState;
    },
    pushState: visit,
    replaceState: visit,
  },
}))
  Object.defineProperty(globalThis, name, { configurable: true, value });

let modules:
  | Promise<{
      router: { navigate(to: string): Promise<void> };
      SessionApp: () => ReactNode;
    }>
  | undefined;
// These modules need a document when they load.
function loadApp() {
  modules ??= (async () => {
    loadTsx();
    const [app, sessionApp] = await Promise.all([
      import('../../src/App.tsx'),
      import('../../src/routing/SessionApp.tsx'),
    ]);
    return {
      router: app.router as { navigate(to: string): Promise<void> },
      SessionApp: sessionApp.SessionApp as () => ReactNode,
    };
  })();
  return modules;
}

type View = {
  readonly textContent: string;
  querySelectorAll(tag: string): unknown[];
};

// The real app with one signed-in account, for tests of a page through token
// renewals. `answer` serves everything but the session itself.
export async function openApp<Container extends View>(
  t: TestContext,
  options: {
    installDom(t: TestContext): { container: Container; doc: object };
    path: string;
    // Without an account, the app starts for a guest.
    signedIn?: boolean;
    workspaces: object;
    role?: string;
    answer(path: string, init?: RequestInit): Response | Promise<Response>;
  },
) {
  let unmount = () => {};
  let release = () => {};
  // Hooks run in order: the page must unmount before the DOM is removed.
  t.after(async () => {
    await act(async () => unmount());
    release();
    await new Promise((resolve) => setTimeout(resolve, 20));
  });
  const { container, doc } = options.installDom(t);
  for (const [name, find] of [
    ['querySelector', () => null],
    ['querySelectorAll', () => []],
  ] as const)
    if (!(name in doc)) Object.assign(doc, { [name]: find });
  let focus: EventListener | undefined;
  t.mock.method(
    globalThis,
    'addEventListener',
    (type: string, listener: EventListener) => {
      if (type === 'focus') focus = listener;
    },
  );
  const server = {
    user: options.signedIn === false ? null : ('user-1' as string | null),
    refreshes: 0,
    // Every request of the page, as "METHOD path".
    sent: [] as string[],
    rejected: '',
    last: '',
    hold: null as Promise<void> | null,
  };
  t.mock.method(globalThis, 'fetch', async (to: string, init?: RequestInit) => {
    if (to === '/api/auth/refresh') {
      server.refreshes++;
      await server.hold;
      if (server.user === null) return new Response(null, { status: 401 });
      const claims = JSON.stringify({
        sid: `sid-${server.user}`,
        sub: server.user,
      });
      server.last = [
        'fixture',
        Buffer.from(claims).toString('base64url'),
        `t${server.refreshes}`,
      ].join('.');
      return Response.json({
        accessToken: server.last,
        expiresAt: new Date(Date.now() + lifetimeMs).toISOString(),
      });
    }
    const bearer = new Headers(init?.headers).get('Authorization');
    if (server.rejected && bearer === `Bearer ${server.rejected}`)
      return new Response(null, { status: 401 });
    if (to === '/api/auth/me')
      return Response.json({
        id: server.user,
        email: 'synth@example.invalid',
        displayName: 'Nguyễn Minh Thử',
        role: options.role,
      });
    if (to === '/api/auth/workspaces') return Response.json(options.workspaces);
    if (to.startsWith('/api/notifications'))
      return Response.json({ items: [], nextCursor: null });
    server.sent.push(`${init?.method ?? 'GET'} ${to}`);
    return options.answer(to, init);
  });
  const { router, SessionApp } = await loadApp();
  // Only Date is fake, so a slow runner cannot expire a token.
  t.mock.timers.enable({ apis: ['Date'], now: Date.now() });
  const root = createRoot(container as unknown as HTMLElement);
  unmount = () => root.unmount();
  const turn = () =>
    act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
  async function see(done: () => boolean, what: string) {
    for (let i = 0; i < 200 && !done(); i++) await turn();
    assert.ok(done(), `${what} in: ${container.textContent}`);
  }
  async function settle() {
    for (let i = 0; i < 20; i++) await turn();
  }
  await act(async () => {
    await router.navigate(options.path);
    root.render(createElement(SessionApp));
  });
  await settle();

  const focusWindow = () => act(async () => focus?.(new Event('focus')));

  // Starts a check of the session and stops before its answer.
  async function startCheck(cause: 'expired' | 'rejected') {
    const { refreshes } = server;
    if (cause === 'expired') t.mock.timers.tick(lifetimeMs + 1);
    else server.rejected = server.last;
    server.hold = new Promise((resolve) => {
      release = () => {
        server.hold = null;
        resolve();
      };
    });
    await focusWindow();
    await see(() => server.refreshes > refreshes, 'the renewal');
    // Only a rejected token covers the page. An expired one is renewed quietly.
    assert.equal(
      container.textContent.includes(checking),
      cause === 'rejected',
    );
    return async () => {
      release();
      await settle();
      assert.ok(!container.textContent.includes(checking));
      assert.equal(server.refreshes, refreshes + 1);
    };
  }
  return { container, server, url, see, settle, focusWindow, startCheck };
}

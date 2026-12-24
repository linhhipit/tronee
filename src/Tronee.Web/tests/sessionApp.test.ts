import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import { act, createElement, StrictMode, type ReactNode } from 'react';
import { createRoot } from 'react-dom/client';
import {
  findButton,
  installDom,
  loadTsx,
  type FakeElement,
} from './identity/dom.ts';

const intentKey = 'tronee.navigation-intent.v1';
const contractPath = '/hop-dong/11111111-1111-4111-8111-111111111111';
const checking = 'Đang kiểm tra phiên…';

type User = { id: string; name: string; notice: string; rights: object };
const tenant = { allowedWorkspaces: ['tenant'], adminPermissions: [] };
const an: User = {
  id: 'user-an',
  name: 'Nguyễn Minh Thử',
  notice: 'Thông báo của Thử',
  rights: tenant,
};
const binh: User = {
  id: 'user-binh',
  name: 'Trần Bảo An',
  notice: 'Thông báo của An',
  rights: tenant,
};

const lifetimeMs = 600_000;

// One browser cookie: `user` owns it, or nobody does.
function createServer(user: User | null) {
  let issued = 0;
  const tokens = new Map<string, User>();
  const server = {
    user,
    refreshes: 0,
    sent: [] as string[],
    revokedTokens: new Set<string>(),
    lastToken: '',
    hold: null as Promise<void> | null,
    routes: {} as Record<string, () => Response>,
    async answer(path: string, init?: RequestInit): Promise<Response> {
      if (path === '/api/auth/refresh') {
        server.refreshes++;
        if (server.hold) await server.hold;
        const owner = server.user;
        if (!owner) return new Response(null, { status: 401 });
        const claims = Buffer.from(
          JSON.stringify({ sid: 'sid-' + owner.id, sub: owner.id }),
        ).toString('base64url');
        const accessToken = ['fixture', claims, `t${++issued}`].join('.');
        tokens.set(accessToken, owner);
        server.lastToken = accessToken;
        return Response.json({
          accessToken,
          expiresAt: new Date(Date.now() + lifetimeMs).toISOString(),
        });
      }
      const token = (
        new Headers(init?.headers).get('Authorization') ?? ''
      ).slice('Bearer '.length);
      const owner = tokens.get(token);
      if (!owner || server.revokedTokens.has(token))
        return new Response(null, { status: 401 });
      if (path === '/api/auth/me')
        return Response.json({
          id: owner.id,
          email: 'synth@example.invalid',
          displayName: owner.name,
        });
      if (path === '/api/auth/workspaces')
        return Response.json({ requiresAdminMfa: false, ...owner.rights });
      server.sent.push(`${owner.id} ${path.split('?')[0]}`);
      const route = server.routes[path.split('?')[0] ?? ''];
      if (route) return route();
      return Response.json({
        items: [
          {
            id: 'n-' + owner.id,
            workspace: 'tenant',
            context: 'support',
            title: owner.notice,
            body: 'Nội dung',
            readAt: null,
          },
        ],
        nextCursor: null,
      });
    },
  };
  return server;
}

function createStorage() {
  const values = new Map<string, string>();
  return {
    getItem: (key: string) => values.get(key) ?? null,
    setItem: (key: string, value: string) => void values.set(key, value),
    removeItem: (key: string) => void values.delete(key),
  };
}

// The router of the app reads these when its module loads, so they stay.
const url = new URL('http://localhost/');
let historyState: unknown = null;
function visit(state: unknown, _title: string, path?: string | URL | null) {
  historyState = state;
  if (path) url.href = new URL(path, url).href;
}
for (const [name, value] of Object.entries({
  location: url,
  history: {
    get state() {
      return historyState;
    },
    pushState: visit,
    replaceState: visit,
  },
  localStorage: createStorage(),
  sessionStorage: createStorage(),
}))
  Object.defineProperty(globalThis, name, { configurable: true, value });

let modules:
  | Promise<{
      router: { navigate(path: string): Promise<void> };
      SessionApp: () => ReactNode;
    }>
  | undefined;
function loadApp() {
  modules ??= (async () => {
    loadTsx();
    const [app, sessionApp] = await Promise.all([
      import('../src/App.tsx'),
      import('../src/routing/SessionApp.tsx'),
    ]);
    return {
      router: app.router,
      SessionApp: sessionApp.SessionApp as () => ReactNode,
    };
  })();
  return modules;
}

function visibleText(node: FakeElement): string {
  if (node.nodeType !== 1) return node.textContent;
  if (node.hasAttribute('hidden')) return '';
  return node.childNodes
    .map((child) => visibleText(child as FakeElement))
    .join('');
}

async function openApp(
  t: TestContext,
  user: User | null,
  path: string,
  strict = false,
) {
  let unmount = () => {};
  let release = () => {};
  // Runs before the globals of the fake DOM go away.
  t.after(async () => {
    await act(async () => unmount());
    // All tests share the session mutex. A failed one must not keep it.
    release();
    await new Promise((resolve) => setTimeout(resolve, 20));
  });
  const { container } = installDom(t);
  const listeners = new Map<string, Set<EventListener>>();
  t.mock.method(
    globalThis,
    'addEventListener',
    (type: string, listener: EventListener) => {
      listeners.set(type, (listeners.get(type) ?? new Set()).add(listener));
    },
  );
  t.mock.method(
    globalThis,
    'removeEventListener',
    (type: string, listener: EventListener) => {
      listeners.get(type)?.delete(listener);
    },
  );
  sessionStorage.removeItem(intentKey);
  const server = createServer(user);
  t.mock.method(globalThis, 'fetch', (input: string, init?: RequestInit) =>
    server.answer(input, init),
  );
  const { router, SessionApp } = await loadApp();
  // Only Date is fake, so a slow runner cannot expire a token.
  t.mock.timers.enable({ apis: ['Date'], now: Date.now() });

  const root = createRoot(container as unknown as HTMLElement);
  unmount = () => root.unmount();
  const text = () => visibleText(container);
  // Every text that was on screen, to find a state that shows for a moment.
  const shown: string[] = [];
  async function turn() {
    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 0));
    });
    shown.push(text());
  }
  async function see(expected: string) {
    for (let i = 0; i < 200 && !text().includes(expected); i++) await turn();
    assert.ok(text().includes(expected), `No "${expected}" in: ${text()}`);
  }
  await act(async () => {
    await router.navigate(path);
    const app = createElement(SessionApp);
    root.render(strict ? createElement(StrictMode, null, app) : app);
  });
  return {
    container,
    server,
    text,
    shown,
    see,
    async settle() {
      for (let i = 0; i < 10; i++) await turn();
    },
    async navigate(to: string) {
      await act(async () => router.navigate(to));
      shown.push(text());
    },
    async click(label: string) {
      const button = findButton(container, label);
      assert.ok(button, `No button "${label}"`);
      await act(async () => button.click());
    },
    async focusWindow() {
      await act(async () => {
        for (const listener of listeners.get('focus') ?? [])
          listener(new Event('focus'));
      });
    },
    expireToken: () => t.mock.timers.tick(lifetimeMs + 1),
    holdRefresh() {
      server.hold = new Promise((resolve) => {
        release = () => {
          server.hold = null;
          resolve();
        };
      });
      return release;
    },
    links: () =>
      container
        .querySelectorAll('a')
        .map((link) => [link.textContent, link.getAttribute('href')]),
  };
}

function assertNoFailure(shown: string[]) {
  for (const text of shown) {
    assert.doesNotMatch(text, /gián đoạn|Chưa thể kết nối|Thử lại|kết thúc/);
  }
}

test('a page opened with an expired token shows its data after the renewal', async (t) => {
  for (const strict of [false, true]) {
    await t.test(strict ? 'StrictMode' : 'production', async (st) => {
      const app = await openApp(st, an, '/', strict);
      await app.see(an.name);
      app.expireToken();
      const release = app.holdRefresh();
      const { refreshes } = app.server;
      app.shown.length = 0;

      await app.navigate('/thong-bao');
      await app.see(checking);
      await app.settle();
      assert.ok(app.text().includes(checking));
      release();
      await app.see(an.notice);
      await app.settle();

      assertNoFailure(app.shown);
      assert.equal(app.server.refreshes, refreshes + 1);
      assert.ok(!app.text().includes(checking));
    });
  }
});

test('a tab that was idle for long can be used at once', async (t) => {
  const app = await openApp(t, an, '/thong-bao');
  await app.see(an.notice);
  await app.navigate('/');
  await app.see(an.name);
  app.expireToken();
  const release = app.holdRefresh();
  const { refreshes } = app.server;
  app.shown.length = 0;
  // The focus starts a check. The click comes before its answer.
  await app.focusWindow();
  await app.navigate('/thong-bao');
  await app.settle();
  release();
  await app.see(an.notice);
  assertNoFailure(app.shown);
  assert.equal(app.server.refreshes, refreshes + 1);
});

test('leaving a page during the renewal does not end in an error', async (t) => {
  const app = await openApp(t, an, '/');
  await app.see(an.name);
  app.expireToken();
  const release = app.holdRefresh();
  const { refreshes } = app.server;
  app.shown.length = 0;
  await app.navigate('/thong-bao');
  await app.settle();
  await app.navigate('/');
  await app.settle();
  assert.ok(app.text().includes(checking));
  release();
  await app.see(an.name);
  assertNoFailure(app.shown);
  assert.equal(app.server.refreshes, refreshes + 1);
});

test('a page keeps its state while a rejected token is renewed, but shows no data', async (t) => {
  const app = await openApp(t, an, '/thong-bao');
  await app.see(an.notice);
  await app.click('Người thuê (1)');
  const filter = findButton(app.container, 'Người thuê (1)');
  app.server.revokedTokens.add(app.server.lastToken);
  const release = app.holdRefresh();
  await app.focusWindow();
  await app.see(checking);
  assert.ok(!app.text().includes(an.notice));

  release();
  await app.see(an.notice);
  // The same element: the page was not mounted again.
  assert.ok(findButton(app.container, 'Người thuê (1)') === filter);
  assert.equal(filter?.getAttribute('aria-pressed'), 'true');
});

test('the keyboard focus returns to a page that was hidden during the check', async (t) => {
  for (const moved of [false, true]) {
    await t.test(
      moved ? 'unless the user moved it' : 'same place',
      async (st) => {
        const app = await openApp(st, an, '/thong-bao');
        await app.see(an.notice);
        const filter = findButton(app.container, 'Người thuê (1)');
        const link = app.container.querySelectorAll('a')[0];
        assert.ok(filter && link);
        filter.focus();
        app.server.revokedTokens.add(app.server.lastToken);
        const release = app.holdRefresh();
        await app.focusWindow();
        await app.see(checking);
        // A browser moves the focus off an element that gets hidden.
        const page = filter.ownerDocument;
        page.activeElement = moved ? link : page.body;
        release();
        await app.see(an.notice);
        // Not assert.equal: it would print the whole fake DOM on a failure.
        assert.ok(page.activeElement === (moved ? link : filter));
      },
    );
  }
});

test('a refresh 401 removes the page that was kept', async (t) => {
  const app = await openApp(t, an, '/thong-bao');
  await app.see(an.notice);
  app.server.revokedTokens.add(app.server.lastToken);
  const release = app.holdRefresh();
  await app.focusWindow();
  await app.see(checking);
  const { length } = app.server.sent;
  app.server.user = null;
  release();
  await app.see('Phiên của bạn đã kết thúc.');
  // Not only hidden: the data has left the page.
  assert.ok(!app.container.textContent.includes(an.notice));
  assert.equal(app.server.sent.length, length);
});

test('another account found during the check never shows or uses the kept page', async (t) => {
  for (const opened of ['before', 'during'] as const) {
    await t.test(`page opened ${opened} the check`, async (st) => {
      const start = opened === 'before' ? '/thong-bao' : '/';
      const app = await openApp(st, an, start);
      await app.see(opened === 'before' ? an.notice : an.name);
      app.server.revokedTokens.add(app.server.lastToken);
      const release = app.holdRefresh();
      await app.focusWindow();
      await app.see(checking);
      if (opened === 'during') await app.navigate('/thong-bao');
      const { length } = app.server.sent;
      app.shown.length = 0;
      app.server.user = binh;
      release();
      await app.see(binh.notice);
      for (const text of app.shown) assert.ok(!text.includes(an.notice));
      assert.ok(!app.container.textContent.includes(an.notice));
      assert.deepEqual(
        [...new Set(app.server.sent.slice(length))],
        ['user-binh /api/notifications'],
      );
    });
  }
});

test('an admin can reach the account page, with or without permissions', async (t) => {
  for (const rights of [
    { allowedWorkspaces: ['admin'], adminPermissions: ['catalog'] },
    { allowedWorkspaces: [], adminPermissions: [] },
  ]) {
    await t.test(JSON.stringify(rights), async (st) => {
      const app = await openApp(st, { ...an, rights }, '/');
      await app.see(an.name);
      const items = app.links().filter(([label]) => label === 'Tài khoản');
      assert.deepEqual(items, [['Tài khoản', '/tai-khoan']]);
      await app.navigate('/tai-khoan');
      await app.see('Đăng xuất');
    });
  }
});

test('the admin menu lists only the pages that exist', async (t) => {
  for (const [adminPermissions, expected] of [
    [['landlord-verification', 'property-review'], ['Duyệt tài sản']],
    [['landlord-verification', 'catalog'], null],
  ] as const) {
    await t.test(adminPermissions.join(), async (st) => {
      const rights = { allowedWorkspaces: ['admin'], adminPermissions };
      const app = await openApp(st, { ...an, rights }, '/');
      await app.see(an.name);
      const menu = app.container
        .querySelectorAll('ul')
        .find((list) => list.getAttribute('aria-label') === 'Mục quản trị');
      assert.deepEqual(
        menu?.querySelectorAll('li').map((item) => item.textContent) ?? null,
        expected,
      );
      assert.equal(menu?.querySelectorAll('a').length, expected?.length);
    });
  }
});

test('home offers sign-in to a guest and names the account after that', async (t) => {
  const app = await openApp(t, null, '/');
  await app.see('Tạo tài khoản');
  assert.ok(app.links().some(([, href]) => href === '/dang-nhap'));
  app.server.user = an;
  await app.focusWindow();
  await app.see(`Bạn đang dùng tài khoản ${an.name}.`);
  assert.ok(!app.text().includes('Tạo tài khoản'));
  const account = app.links().filter(([label]) => label === 'Tài khoản');
  assert.equal(account.length, 1);
});

test('a contract link is done once its page is on screen', async (t) => {
  const app = await openApp(t, null, contractPath);
  await app.see('Đăng nhập lại để tiếp tục');
  assert.ok(sessionStorage.getItem(intentKey)?.includes(contractPath));
  app.server.user = an;
  await app.focusWindow();
  await app.see('chưa khả dụng');
  await app.settle();
  assert.equal(sessionStorage.getItem(intentKey), null);
});

test('a public listing stays on screen in every state of the session', async (t) => {
  const id = '22222222-2222-4222-8222-222222222222';
  const name = 'Khu trọ Nắng Mai';
  const app = await openApp(t, an, '/');
  await app.see(an.name);
  const { answer } = app.server;
  app.server.answer = async (path, init) => {
    if (path !== `/api/public/properties/${id}`) return answer(path, init);
    assert.equal(new Headers(init?.headers).has('Authorization'), false);
    return Response.json({
      id,
      rentalMode: 'ByRoom',
      name,
      description: 'Gần công viên.',
      addressLine: '123 Đường Hoa Sứ',
      media: [],
      rooms: [],
    });
  };
  app.server.revokedTokens.add(app.server.lastToken);
  const release = app.holdRefresh();
  await app.focusWindow();
  await app.see(checking);

  // Opened during the check, which has no answer yet.
  await app.navigate(`/tin-dang/${id}`);
  await app.see(name);
  app.shown.length = 0;
  app.server.user = null;
  release();
  await app.settle();
  // The session has ended: only the home page asks to sign in again.
  for (const text of app.shown) assert.ok(text.includes(name), text);
  await app.navigate('/');
  await app.see('Phiên của bạn đã kết thúc.');
});

const rentalId = '22222222-2222-4222-8222-222222222222';
const rentalNotice = {
  id: '33333333-3333-4333-8333-333333333333',
  workspace: 'tenant',
  context: 'rental',
  title: 'Yêu cầu thuê được chấp nhận',
  body: 'Mở Tronee để xem.',
  readAt: null,
};
const noticePath = `/api/notifications/${rentalNotice.id}`;

test('a rental notice opens its request and is read only once the request is on screen', async (t) => {
  const app = await openApp(t, an, '/');
  await app.see(an.name);
  let detail = () => new Response(null, { status: 503 });
  Object.assign(app.server.routes, {
    '/api/notifications': () =>
      Response.json({ items: [rentalNotice], nextCursor: null }),
    [`${noticePath}/resolve`]: () =>
      Response.json({
        status: 'available',
        workspace: 'tenant',
        hint: { type: 'rental-request', id: rentalId },
      }),
    [`${noticePath}/confirm-opened`]: () =>
      Response.json({ readAt: '2026-12-24T00:00:00Z' }),
    [`/api/rental-requests/${rentalId}`]: () => detail(),
  });
  const confirmed = () =>
    app.server.sent.filter((line) => line.endsWith('/confirm-opened')).length;

  await app.navigate('/thong-bao');
  await app.see(rentalNotice.title);
  await app.click('Mở thông báo');
  await app.see('Chi tiết yêu cầu thuê');
  await app.see('Thử lại');
  await app.settle();
  assert.equal(new URL(location.href).pathname, `/yeu-cau-thue/${rentalId}`);
  assert.equal(confirmed(), 0);

  detail = () =>
    Response.json({
      id: rentalId,
      status: 'Pending',
      place: {
        propertyId: rentalId,
        roomId: null,
        propertyName: 'Nhà mẫu',
        roomNumber: null,
        addressLine: 'Số 1',
        wardName: null,
        provinceName: null,
      },
      terms: {
        startDate: '2027-01-10',
        endDate: '2027-04-10',
        occupants: 1,
        monthlyRent: 3000000,
        depositAmount: 3000000,
        paymentDay: 5,
        rulesText: null,
      },
      rejectedReason: null,
      deposit: null,
      createdAt: '2026-12-24T00:00:00Z',
      updatedAt: '2026-12-24T00:00:00Z',
      canWithdraw: true,
    });
  await app.click('Thử lại');
  await app.see('Nhà mẫu');
  await app.settle();
  assert.equal(confirmed(), 1);
});

test('a rental notice that cannot be opened stays in the inbox, unread', async (t) => {
  const app = await openApp(t, an, '/');
  await app.see(an.name);
  Object.assign(app.server.routes, {
    '/api/notifications': () =>
      Response.json({ items: [rentalNotice], nextCursor: null }),
    [`${noticePath}/resolve`]: () =>
      Response.json(
        { code: 'notification_target_forbidden', title: 'x' },
        { status: 403 },
      ),
  });
  await app.navigate('/thong-bao');
  await app.see(rentalNotice.title);
  await app.click('Mở thông báo');
  await app.see('Không thể mở nội dung này');
  assert.equal(new URL(location.href).pathname, '/thong-bao');
  assert.ok(app.text().includes('1 thông báo chưa đọc'));
});

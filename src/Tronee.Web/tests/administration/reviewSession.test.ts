import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import { act, createElement, type ReactNode } from 'react';
import { createRoot } from 'react-dom/client';
import { loadTsx } from '../identity/dom.ts';
import { fields, installDom, pick, press, write } from './support.ts';

const lifetimeMs = 600_000;
const id = 'cccccccc-1111-2222-3333-444444444444';
const api = `/api/admin/property-applications/${id}`;
const path = `/quan-tri/duyet-tai-san/${id}`;
const checking = 'Đang kiểm tra phiên…';
const property = {
  id,
  name: 'Khu trọ Bình Minh',
  description: 'Gần trường học',
  propertyTypeCode: 'ROOMING_HOUSE',
  addressLine: '45 Lê Lợi',
  wardCode: '00004',
  latitude: 21.03,
  longitude: 105.81,
  status: 'Pending',
  monthlyRent: null,
  rejectedReason: null,
  reviewedAt: null,
  version: 3,
  evidenceId: 'evidence-1',
  submission: 'FirstProperty',
};

// The router of the app reads these when its module loads, so they stay.
const url = new URL('http://localhost/');
let historyState: unknown = null;
function visit(state: unknown, _title: string, next?: string | URL | null) {
  historyState = state;
  if (next) url.href = new URL(next, url).href;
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
}))
  Object.defineProperty(globalThis, name, { configurable: true, value });

loadTsx();
// These modules need a document when they load.
async function loadApp() {
  const [app, sessionApp] = await Promise.all([
    import('../../src/App.tsx'),
    import('../../src/routing/SessionApp.tsx'),
  ]);
  return {
    router: app.router as { navigate(to: string): Promise<void> },
    SessionApp: sessionApp.SessionApp as () => ReactNode,
  };
}

// The real app around the review page, with one signed-in Admin.
async function openReview(t: TestContext) {
  let unmount = () => {};
  let release = () => {};
  t.after(async () => {
    await act(async () => unmount());
    release();
    await new Promise((resolve) => setTimeout(resolve, 20));
  });
  const { container } = installDom(t);
  let focus: EventListener | undefined;
  t.mock.method(
    globalThis,
    'addEventListener',
    (type: string, listener: EventListener) => {
      if (type === 'focus') focus = listener;
    },
  );
  const server = {
    issued: 0,
    refreshes: 0,
    reads: 0,
    decisions: [] as { reason: string }[],
    rejected: '',
    last: '',
    hold: null as Promise<void> | null,
  };
  t.mock.method(globalThis, 'fetch', async (to: string, init?: RequestInit) => {
    if (to === '/api/auth/refresh') {
      server.refreshes++;
      await server.hold;
      const claims = Buffer.from('{"sid":"s","sub":"admin"}');
      server.last = [
        'fixture',
        claims.toString('base64url'),
        `t${++server.issued}`,
      ].join('.');
      return Response.json({
        accessToken: server.last,
        expiresAt: new Date(Date.now() + lifetimeMs).toISOString(),
      });
    }
    const bearer = new Headers(init?.headers).get('Authorization');
    if (bearer === `Bearer ${server.rejected}`)
      return new Response(null, { status: 401 });
    if (to === '/api/auth/me')
      return Response.json({
        id: 'admin',
        email: 'admin@example.invalid',
        displayName: 'Admin',
      });
    if (to === '/api/auth/workspaces')
      return Response.json({
        allowedWorkspaces: ['admin'],
        adminPermissions: ['property-review'],
        requiresAdminMfa: false,
      });
    if (to === `${api}/decision`) {
      server.decisions.push(JSON.parse(String(init?.body)));
      return Response.json({ ...property, status: 'Rejected', version: 4 });
    }
    if (to === api) {
      server.reads++;
      return Response.json({
        property,
        applicantCapacity: 'Owner',
        documents: [],
        screening: 'Checked',
      });
    }
    return Response.json({ items: [], nextCursor: null });
  });
  const { router, SessionApp } = await loadApp();
  // Only Date is fake, so a slow runner cannot expire a token.
  t.mock.timers.enable({ apis: ['Date'], now: Date.now() });
  const root = createRoot(container as unknown as HTMLElement);
  unmount = () => root.unmount();
  const see = async (done: () => boolean, what: string) => {
    for (let i = 0; i < 200 && !done(); i++)
      await act(async () => {
        await new Promise((resolve) => setTimeout(resolve, 0));
      });
    assert.ok(done(), `${what} in: ${container.textContent}`);
  };
  await act(async () => {
    await router.navigate(path);
    root.render(createElement(SessionApp));
  });
  await see(() => fields(container, 'reason').length > 0, 'the form');
  return {
    container,
    server,
    see,
    async settle() {
      for (let i = 0; i < 20; i++)
        await act(async () => {
          await new Promise((resolve) => setTimeout(resolve, 0));
        });
    },
    expireToken: () => t.mock.timers.tick(lifetimeMs + 1),
    async focusWindow() {
      await act(async () => focus?.(new Event('focus')));
    },
    holdRefresh() {
      server.hold = new Promise((resolve) => {
        release = () => {
          server.hold = null;
          resolve();
        };
      });
      return () => release();
    },
  };
}

for (const cause of ['expired', 'rejected'] as const) {
  test(`a decision being written survives the renewal of an ${cause} token`, async (t) => {
    const app = await openReview(t);
    const { container, server } = app;
    await pick(container, 'choice', 1);
    await write(container, 'reason', 'Ảnh giấy chứng nhận bị mờ');
    const [area] = fields(container, 'reason');
    const { reads, refreshes } = server;
    if (cause === 'expired') app.expireToken();
    else server.rejected = server.last;
    const release = app.holdRefresh();
    await app.focusWindow();
    await app.see(() => server.refreshes > refreshes, 'the renewal');
    // Only a rejected token covers the page. An expired one is renewed quietly.
    assert.equal(
      container.textContent.includes(checking),
      cause === 'rejected',
    );

    release();
    await app.settle();
    assert.ok(!container.textContent.includes(checking));
    assert.equal(server.refreshes, refreshes + 1);
    assert.equal(server.reads, reads, 'the application is not read again');
    // The same element with the same text: the form was not mounted again.
    assert.ok(fields(container, 'reason')[0] === area);
    assert.equal(area?.value, 'Ảnh giấy chứng nhận bị mờ');
    await press(container, 'Từ chối hồ sơ');
    assert.deepEqual(
      server.decisions.map(({ reason }) => reason),
      ['Ảnh giấy chứng nhận bị mờ'],
    );
  });
}

test('a decision made during the check is known not to be sent and can be sent again', async (t) => {
  const app = await openReview(t);
  const { container, server } = app;
  await pick(container, 'choice', 1);
  await write(container, 'reason', 'Ảnh mờ');
  const { reads } = server;
  server.rejected = server.last;
  const release = app.holdRefresh();
  await app.focusWindow();
  await app.see(() => container.textContent.includes(checking), 'the check');
  await press(container, 'Từ chối hồ sơ');
  release();
  await app.see(() => !container.textContent.includes(checking), 'the end');
  assert.equal(server.decisions.length, 0);
  assert.match(container.textContent, /Yêu cầu chưa được gửi/);
  assert.doesNotMatch(container.textContent, /Chưa rõ quyết định/);
  assert.equal(server.reads, reads);
  await press(container, 'Từ chối hồ sơ');
  assert.equal(server.decisions.length, 1);
});

test('a decision sent with an expired token is written once after the renewal', async (t) => {
  const app = await openReview(t);
  const { container, server } = app;
  await pick(container, 'choice', 1);
  await write(container, 'reason', 'Ảnh mờ');
  app.expireToken();
  await press(container, 'Từ chối hồ sơ');
  await app.settle();
  assert.equal(server.decisions.length, 1);
  assert.match(container.textContent, /Đã từ chối/);
});

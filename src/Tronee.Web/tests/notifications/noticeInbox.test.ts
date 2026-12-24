import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  announcesNewRights,
  confirmNoticeOpened,
  openNotice,
  readNoticeInbox,
} from '../../src/features/notifications/noticeInbox.ts';
import { IdentityError } from '../../src/features/identity/identityApi.ts';

const notice = (id: string, more: object = {}) => ({
  id,
  workspace: 'tenant',
  kind: 'contract-ready',
  context: 'contract',
  title: 'Hợp đồng đã sẵn sàng',
  body: 'Mở Tronee để xem.',
  createdAt: '2026-12-23T01:00:00Z',
  readAt: null,
  ...more,
});
const page = (items: unknown, nextCursor: unknown = null) =>
  Response.json({
    items,
    unread: { all: 1, tenant: 1, landlord: 0 },
    nextCursor,
  });
const { signal } = new AbortController();
const invalid = (error: unknown) =>
  error instanceof IdentityError && error.code === 'response_invalid';

test('reads every page once and keeps only what the notice center shows', async () => {
  const paths: string[] = [];
  const answers = [
    page([notice('n1'), notice('n2')], 'a+b/c='),
    page([
      notice('n2', { readAt: '2026-12-23T02:00:00Z' }),
      notice('n3', { workspace: null }),
    ]),
  ];
  const rows = await readNoticeInbox(async (path, init) => {
    assert.equal(init?.signal, signal);
    paths.push(path);
    return answers.shift()!;
  }, signal);

  assert.deepEqual(paths, [
    '/api/notifications?limit=100',
    '/api/notifications?limit=100&cursor=a%2Bb%2Fc%3D',
  ]);
  assert.deepEqual(
    rows.map(({ id, workspace, readAt }) => [id, workspace, readAt]),
    [
      ['n1', 'tenant', null],
      ['n2', 'tenant', '2026-12-23T02:00:00Z'],
      ['n3', null, null],
    ],
  );
  assert.deepEqual(rows[0], {
    id: 'n1',
    workspace: 'tenant',
    context: 'contract',
    title: 'Hợp đồng đã sẵn sàng',
    body: 'Mở Tronee để xem.',
    readAt: null,
    target: null,
  });
});

test('refuses an answer that is not an inbox instead of showing it as empty', async () => {
  const bad = [
    () => Response.json({}),
    () => Response.json(null),
    () => page([{ ...notice('n1'), title: 7 }]),
    () => page([null]),
    () => page([], 7),
    () => page([], ''),
  ];
  for (const answer of bad) {
    await assert.rejects(
      readNoticeInbox(async () => answer(), signal),
      invalid,
    );
  }
  await assert.rejects(
    readNoticeInbox(async () => new Response(null, { status: 503 }), signal),
    (error: unknown) => error instanceof IdentityError && error.status === 503,
  );
});

test('stops a cursor chain that never ends', async () => {
  let reads = 0;
  await assert.rejects(
    readNoticeInbox(async () => page([], `c${++reads}`), signal),
    invalid,
  );
  assert.equal(reads, 100);
});

test('a landlord approval asks for the rights only while they are missing', async () => {
  const rows = await readNoticeInbox(
    async () => page([notice('n1', { context: 'landlord-approved' })]),
    signal,
  );
  assert.equal(announcesNewRights(rows, ['tenant']), true);
  assert.equal(announcesNewRights(rows, ['tenant', 'landlord']), false);
  assert.equal(announcesNewRights([], ['tenant']), false);
});

const requestId = '22222222-2222-4222-8222-222222222222';
const resolved = (type: string, workspace: unknown, id: unknown = requestId) =>
  Response.json({ status: 'available', workspace, hint: { type, id } });

test('a rental or deposit notice opens the request of its own side', async () => {
  for (const [type, workspace, path] of [
    ['rental-request', 'landlord', `/chu-tro/yeu-cau-thue/${requestId}`],
    ['rental-request', 'tenant', `/yeu-cau-thue/${requestId}`],
    ['deposit', 'tenant', `/yeu-cau-thue/${requestId}`],
  ] as const) {
    const asked: string[] = [];
    const result = await openNotice(
      async (url) => {
        asked.push(url);
        return resolved(type, workspace);
      },
      'n1',
      signal,
    );
    assert.deepEqual(result, { kind: 'open', workspace, path });
    assert.deepEqual(asked, ['/api/notifications/n1/resolve']);
  }
});

test('a notice that cannot be opened says why and gives no path', async () => {
  const problem = (status: number, code: string) =>
    Response.json({ code, title: 'x' }, { status });
  for (const [answer, kind] of [
    [() => problem(403, 'notification_target_forbidden'), 'blocked'],
    [() => problem(410, 'notification_target_expired'), 'expired'],
    [() => problem(404, 'notification_target_deleted'), 'deleted'],
    [() => problem(404, 'notification_target_unavailable'), 'unavailable'],
    [() => problem(503, 'x'), 'retry'],
    [() => resolved('contract', 'tenant'), 'unavailable'],
    [() => resolved('rental-request', 'admin'), 'unavailable'],
    [() => resolved('rental-request', 'tenant', '../tai-khoan'), 'unavailable'],
  ] as const)
    assert.deepEqual(await openNotice(async () => answer(), 'n1', signal), {
      kind,
    });
});

test('an opened notice is confirmed with the target that the server gave', async () => {
  const calls: [string, string | undefined, unknown][] = [];
  await confirmNoticeOpened(
    async (url, init) => {
      calls.push([url, init?.method, init?.body]);
      return init?.method === 'POST'
        ? Response.json({ readAt: '2026-12-24T00:00:00Z' })
        : resolved('deposit', 'tenant');
    },
    'n1',
    signal,
  );
  assert.deepEqual(calls, [
    ['/api/notifications/n1/resolve', undefined, undefined],
    [
      '/api/notifications/n1/confirm-opened',
      'POST',
      JSON.stringify({ hint: { type: 'deposit', id: requestId } }),
    ],
  ]);
});

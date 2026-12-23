import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  buildShellNavigation,
  sessionFromAccess,
} from '../../src/shell/navigation.ts';
import type { ShellSession } from '../../src/shell/navigation.ts';

test('lists the public destinations in IA order with sign-in intent', () => {
  const navigation = buildShellNavigation({ kind: 'guest' });

  assert.equal(navigation.state, 'ready');
  assert.equal(navigation.workspace, 'public');
  assert.deepEqual(navigation.items, [
    { id: 'search', label: 'Tìm chỗ thuê' },
    { id: 'saved-listings', label: 'Chỗ thuê đã lưu', requiresSignIn: true },
    { id: 'post-listing', label: 'Cho thuê trên Tronee', requiresSignIn: true },
    { id: 'sign-in', label: 'Đăng nhập' },
  ]);
});

test('lets a landlord switch to renting and back with either capability projection', () => {
  for (const capabilities of [['LANDLORD'], ['TENANT', 'LANDLORD']]) {
    const session: ShellSession = {
      kind: 'customer',
      capabilities,
      destinations: {
        landlord: ['chat', 'properties', 'tenant-rent', 'properties'],
        tenant: ['landlord-finances', 'tenant-rent', 'search', 'chat'],
      },
    };

    const landlord = buildShellNavigation(session, 'landlord');
    assert.deepEqual(landlord.workspaces, [
      { id: 'tenant', label: 'Người thuê' },
      { id: 'landlord', label: 'Chủ trọ' },
    ]);
    assert.equal(landlord.workspace, 'landlord');
    assert.deepEqual(landlord.items, [
      { id: 'properties', label: 'Tài sản' },
      { id: 'chat', label: 'Tin nhắn' },
    ]);

    const tenant = buildShellNavigation(session, 'tenant');
    assert.equal(tenant.state, 'ready');
    assert.equal(tenant.workspace, 'tenant');
    assert.deepEqual(tenant.items, [
      { id: 'search', label: 'Tìm chỗ thuê' },
      { id: 'tenant-rent', label: 'Tiền thuê' },
      { id: 'chat', label: 'Tin nhắn' },
    ]);
    assert.deepEqual(buildShellNavigation(session, 'landlord'), landlord);
  }
});

test('preserves landlord task order and Vietnamese labels when destinations are shuffled', () => {
  const landlord = [
    'account',
    'support',
    'landlord-finances',
    'notifications',
    'rental-requests',
    'chat',
    'landlord-contracts',
    'properties',
    'landlord-tasks',
  ];

  assert.deepEqual(
    buildShellNavigation(
      {
        kind: 'customer',
        capabilities: ['LANDLORD'],
        destinations: { landlord },
      },
      'landlord',
    ).items.map(({ label }) => label),
    [
      'Việc cần làm',
      'Tài sản',
      'Yêu cầu',
      'Hợp đồng',
      'Thu chi',
      'Tin nhắn',
      'Thông báo',
      'Tài khoản',
      'Hỗ trợ',
    ],
  );
});

test('shows onboarding in the tenant menu and rejects a landlord workspace request', () => {
  const session: ShellSession = {
    kind: 'customer',
    capabilities: ['TENANT'],
    destinations: {
      landlord: ['properties'],
      tenant: ['post-listing', 'account', 'rental-journey', 'properties'],
    },
  };
  const tenant = buildShellNavigation(session);

  assert.equal(tenant.workspace, 'tenant');
  assert.deepEqual(tenant.items, [
    { id: 'rental-journey', label: 'Việc thuê' },
    { id: 'account', label: 'Tài khoản' },
    { id: 'post-listing', label: 'Cho thuê trên Tronee' },
  ]);
  assert.deepEqual(buildShellNavigation(session, 'landlord'), {
    state: 'forbidden',
    workspace: null,
    workspaces: [{ id: 'tenant', label: 'Người thuê' }],
    items: [],
  });
});

test('uses separate destination lists even when both catalogs contain the same item', () => {
  const session: ShellSession = {
    kind: 'customer',
    capabilities: ['LANDLORD'],
    destinations: {
      landlord: ['chat', 'account'],
      tenant: ['search', 'notifications'],
    },
  };
  const tenant = buildShellNavigation(session, 'tenant');
  assert.deepEqual(
    tenant.items.map(({ id }) => id),
    ['search', 'notifications'],
  );

  const landlord = buildShellNavigation(session, 'landlord');
  assert.deepEqual(
    landlord.items.map(({ id }) => id),
    ['chat', 'account'],
  );
});

test('distinguishes unresolved session and workspace projections from an empty menu', () => {
  assert.deepEqual(buildShellNavigation({ kind: 'unknown' }, 'landlord'), {
    state: 'unknown',
    workspace: null,
    workspaces: [],
    items: [],
  });

  const cases = [
    { destinations: { landlord: ['properties'] }, state: 'unknown' },
    {
      destinations: { landlord: ['properties'], tenant: null },
      state: 'unknown',
    },
    { destinations: { landlord: ['properties'], tenant: [] }, state: 'empty' },
  ] as const;
  for (const { destinations, state } of cases) {
    const session: ShellSession = {
      kind: 'customer',
      capabilities: ['LANDLORD'],
      destinations,
    };
    const tenant = buildShellNavigation(session, 'tenant');

    assert.equal(tenant.state, state);
    assert.equal(tenant.workspace, 'tenant');
    assert.deepEqual(tenant.items, []);
    assert.equal(buildShellNavigation(session, 'landlord').state, 'ready');
  }

  assert.equal(
    buildShellNavigation({ kind: 'admin', permissions: null }).state,
    'unknown',
  );
  assert.equal(
    buildShellNavigation({ kind: 'admin', permissions: [] }).state,
    'empty',
  );
});

test('removes stale menu items and rejects a revoked workspace', () => {
  const session: ShellSession = {
    kind: 'customer',
    capabilities: ['LANDLORD', 'TENANT'],
    destinations: {
      landlord: ['properties', 'landlord-finances'],
      tenant: ['search', 'tenant-rent'],
    },
  };
  assert.equal(buildShellNavigation(session, 'tenant').items.length, 2);
  assert.equal(buildShellNavigation(session).items.length, 2);

  const narrowed = { ...session, destinations: { tenant: ['search'] } };
  assert.deepEqual(buildShellNavigation(narrowed, 'tenant').items, [
    { id: 'search', label: 'Tìm chỗ thuê' },
  ]);
  assert.equal(buildShellNavigation(narrowed, 'landlord').state, 'unknown');
  assert.deepEqual(buildShellNavigation(narrowed, 'landlord').items, []);

  const tenantOnly = { ...session, capabilities: ['TENANT'] };
  const revoked = buildShellNavigation(tenantOnly, 'landlord');
  assert.equal(revoked.state, 'forbidden');
  assert.equal(revoked.workspace, null);
  assert.deepEqual(revoked.items, []);
  assert.equal(buildShellNavigation(tenantOnly).workspace, 'tenant');
});

test('keeps Admin in its own realm and ignores mismatched destinations', () => {
  const admin: ShellSession = {
    kind: 'admin',
    permissions: ['reconciliation', 'property-review', 'account', 'search'],
  };
  assert.deepEqual(buildShellNavigation(admin).items, [
    { id: 'property-review', label: 'Duyệt tài sản' },
    { id: 'reconciliation', label: 'Đối soát' },
  ]);
  for (const workspace of ['public', 'tenant', 'landlord']) {
    const navigation = buildShellNavigation(admin, workspace);
    assert.equal(navigation.state, 'forbidden');
    assert.deepEqual(navigation.items, []);
  }
  assert.equal(
    buildShellNavigation({ kind: 'guest' }, 'admin').state,
    'forbidden',
  );
  assert.equal(
    buildShellNavigation(
      {
        kind: 'customer',
        capabilities: ['TENANT', 'ADMIN'],
        destinations: { tenant: ['property-review'] },
      },
      'admin',
    ).state,
    'forbidden',
  );
});

test('ignores future capability and destination values and rejects unrecognized workspaces', () => {
  assert.equal(
    buildShellNavigation({
      kind: 'customer',
      capabilities: ['FUTURE'],
      destinations: { landlord: ['properties'], tenant: ['search'] },
    }).state,
    'empty',
  );
  const session: ShellSession = {
    kind: 'customer',
    capabilities: ['LANDLORD'],
    destinations: { landlord: ['future-id', '__proto__'] },
  };
  assert.deepEqual(buildShellNavigation(session, 'landlord').items, []);
  for (const workspace of ['public', '', 'constructor', '__proto__']) {
    assert.equal(buildShellNavigation(session, workspace).state, 'forbidden');
  }
});

test('returns fresh workspaces and menu items on each call', () => {
  const session: ShellSession = { kind: 'guest' };
  const navigation = buildShellNavigation(session);
  assert.ok(navigation.items[0]);
  assert.ok(navigation.workspaces[0]);
  Object.assign(navigation.items[0], { label: 'Đã sửa' });
  Object.assign(navigation.workspaces[0], { label: 'Đã sửa' });

  const next = buildShellNavigation(session);
  assert.equal(next.items[0]?.label, 'Tìm chỗ thuê');
  assert.equal(next.workspaces[0]?.label, 'Khám phá');
});

test('D57-149 only exposes the destinations of explicitly projected Admin grants', () => {
  const ids = [
    'account-management',
    'landlord-verification',
    'property-review',
    'catalog',
    'support',
    'disputes',
    'reconciliation',
    'deposit-exceptions',
  ];
  for (const id of ids) {
    const nav = buildShellNavigation({
      kind: 'admin',
      destinations: ids,
      permissions: [id],
    });
    assert.equal(nav.workspace, 'admin');
    assert.deepEqual(
      nav.items.map((item) => item.id),
      [id],
    );
  }
  const dual = {
    kind: 'customer',
    capabilities: ['TENANT', 'LANDLORD', 'ADMIN'],
    destinations: { tenant: [], landlord: [] },
    adminPermissions: ['support'],
  } satisfies ShellSession;
  assert.equal(buildShellNavigation(dual).workspace, 'tenant');
  assert.deepEqual(
    buildShellNavigation(dual, 'admin').items.map((item) => item.id),
    ['support'],
  );
  assert.equal(
    buildShellNavigation({ ...dual, adminPermissions: ['future'] }, 'admin')
      .state,
    'forbidden',
  );
  assert.equal(
    buildShellNavigation({ kind: 'admin', destinations: ids }).workspaces
      .length,
    0,
  );
});

for (const kind of ['admin', 'customer'] as const) {
  function session(permissions: readonly string[]): ShellSession {
    return kind === 'admin'
      ? { kind, permissions, destinations: ['review-moderation'] }
      : {
          kind,
          capabilities: ['TENANT', 'ADMIN'],
          destinations: { tenant: ['review-moderation'] },
          adminPermissions: permissions,
        };
  }

  test(`PROP-13 shows review moderation with its own grant in the ${kind} session`, () => {
    const moderation = {
      id: 'review-moderation',
      label: 'Kiểm duyệt đánh giá',
    };
    const navigation = buildShellNavigation(
      session(['review-moderation']),
      'admin',
    );
    assert.equal(navigation.state, 'ready');
    assert.equal(navigation.workspace, 'admin');
    assert.ok(navigation.workspaces.some(({ id }) => id === 'admin'));
    assert.deepEqual(navigation.items, [moderation]);

    const withCatalog = buildShellNavigation(
      session(['review-moderation', 'catalog']),
      'admin',
    );
    assert.deepEqual(withCatalog.items, [
      { id: 'catalog', label: 'Danh mục' },
      moderation,
    ]);
  });

  test(`PROP-13 hides review moderation without its grant in the ${kind} session`, () => {
    assert.deepEqual(
      buildShellNavigation(session(['catalog']), 'admin').items,
      [{ id: 'catalog', label: 'Danh mục' }],
    );
    assert.equal(buildShellNavigation(session([]), 'admin').state, 'forbidden');
  });
}

test('projects the rights of the API and lists only what a feature serves', () => {
  const paths = { notifications: '/thong-bao', account: '/tai-khoan' };
  const session = sessionFromAccess(
    { allowedWorkspaces: ['tenant', 'landlord'], adminPermissions: [] },
    paths,
  );
  for (const workspace of ['tenant', 'landlord'] as const) {
    const navigation = buildShellNavigation(session, workspace);
    assert.equal(navigation.workspace, workspace);
    assert.deepEqual(navigation.items.map(({ id }) => id).sort(), [
      'account',
      'notifications',
    ]);
  }

  const tenantOnly = sessionFromAccess(
    { allowedWorkspaces: ['tenant'], adminPermissions: [] },
    paths,
  );
  assert.equal(buildShellNavigation(tenantOnly, 'landlord').state, 'forbidden');
});

test('an account without a customer workspace gets only the admin workspace', () => {
  const session = sessionFromAccess(
    { allowedWorkspaces: ['admin'], adminPermissions: ['catalog'] },
    {},
  );
  const navigation = buildShellNavigation(session);
  assert.equal(navigation.workspace, 'admin');
  assert.deepEqual(navigation.items, [{ id: 'catalog', label: 'Danh mục' }]);
  assert.equal(
    buildShellNavigation(
      sessionFromAccess({ allowedWorkspaces: [], adminPermissions: [] }, {}),
    ).state,
    'empty',
  );
});

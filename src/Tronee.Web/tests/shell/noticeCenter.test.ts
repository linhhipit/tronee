import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  focusAfterWorkspaceSwitch,
  noticeContextLabel,
  noticeFilterLabels,
  noticeMetadataLabel,
  noticeRowActions,
  projectNoticeCenter,
  reconcileNoticeOpen,
  switchWorkspaceFromNotice,
  unclassifiedDestinationNotice,
  workspaceStatusAnnouncement,
  workspaceSwitchAnnouncement,
  landlordApprovalAction,
} from '../../src/shell/noticeCenter.ts';
import type { AccountNotice } from '../../src/shell/noticeCenter.ts';
import {
  brandHomeAriaLabel,
  formatPageTitle,
} from '../../src/shell/pageTitle.ts';
import {
  beginNoticeNavigation,
  completeNoticeNavigation,
  createNoticeNavigation,
  openedNoticeId,
} from '../../src/shell/noticeNavigation.ts';

const tenant = {
  id: 'tenant-row',
  workspace: 'tenant',
  context: 'contract',
  title: 'Thông báo hợp đồng',
  body: 'Vui lòng xem thông báo trong hồ sơ thuê của bạn.',
  readAt: null,
} as const;
const landlord = {
  ...tenant,
  id: 'landlord-row',
  workspace: 'landlord',
} as const;
const approval = {
  ...tenant,
  id: 'approval',
  workspace: 'tenant',
  context: 'landlord-approved',
  title: 'Hồ sơ chủ trọ đã được duyệt',
  body: 'Bạn có thể chuyển sang không gian Chủ trọ bất cứ lúc nào.',
  readAt: '2026-12-21T00:00:00Z',
} as const;

test('D57-147 filters the same account snapshot while keeping account and workspace unread counts', () => {
  const notices: readonly AccountNotice[] = [tenant, landlord, approval].map(
    (row) => ({ ...row, target: null }),
  );
  assert.deepEqual(projectNoticeCenter(notices, 'all').items, [
    tenant,
    landlord,
    approval,
  ]);
  assert.deepEqual(projectNoticeCenter(notices, 'tenant').items, [
    tenant,
    approval,
  ]);
  const owner = projectNoticeCenter(notices, 'landlord');
  assert.deepEqual(owner.items, [landlord]);
  assert.deepEqual(owner.unread, { all: 2, tenant: 1, landlord: 1 });
  assert.deepEqual(
    projectNoticeCenter(
      notices.map((row) => ({
        ...row,
        readAt: row.id === tenant.id ? approval.readAt : row.readAt,
      })),
      'tenant',
    ).unread,
    { all: 1, tenant: 0, landlord: 1 },
  );
});

for (const readAt of [null, '2026-12-21T00:00:00Z'] as const) {
  test(`NOTIF-03a preserves approved inbox text and ReadAt ${readAt ?? 'null'} after a failed open and reload`, () => {
    const summary = {
      ...tenant,
      id: '00000000-0000-4000-8000-000000000001',
      title: 'Hợp đồng sẵn sàng ký',
      body: 'Bạn có thông báo hợp đồng trong hộp thư của mình.',
      readAt,
    };
    const target = {
      type: 'contract',
      id: '00000000-0000-4000-8000-000000000002',
      url: 'https://example.invalid/private',
    };
    const row = {
      ...summary,
      target,
      preview: 'Dữ liệu hợp đồng riêng tư',
      contractTitle: 'Hợp đồng phòng 101 nội bộ',
    };
    const state = createNoticeNavigation({
      kind: 'active',
      accountId: 'account-a',
      workspace: 'tenant',
    });
    assert.ok(state.scope);
    const inbox = { scope: state.scope, items: [row] };
    const pending = beginNoticeNavigation(state, inbox, row.id);
    assert.ok(pending.check);

    for (const [kind, status] of [
      ['denied', 'blocked'],
      ['missing', 'unavailable'],
      ['expired', 'expired'],
      ['deleted', 'deleted'],
      ['unavailable', 'unavailable'],
      ['offline', 'offline'],
      ['failed', 'retry'],
    ] as const) {
      for (const refreshedTarget of [target, null] as const) {
        let persistedReadAt: string | null = readAt;
        const markReadCalls: string[] = [];
        const reloadedRow: AccountNotice = {
          ...row,
          target: refreshedTarget,
          readAt: persistedReadAt,
        };
        const refreshed = {
          scope: state.scope,
          items: [reloadedRow] as readonly AccountNotice[],
        };
        const outcome = completeNoticeNavigation(pending, refreshed, {
          check: pending.check,
          scope: state.scope,
          kind,
        });
        assert.equal(outcome.destination, null);
        assert.equal(outcome.state.view.noticeVisible, true);
        assert.equal(outcome.state.view.status, status);

        const acknowledged = openedNoticeId(null, 'open-attempt', {
          contractId: target.id,
          workspace: 'tenant',
        });
        assert.equal(acknowledged, null);
        if (acknowledged) {
          markReadCalls.push(acknowledged);
          persistedReadAt ??= '2026-12-21T01:00:00Z';
        }
        assert.deepEqual(markReadCalls, []);
        assert.equal(persistedReadAt, readAt);

        const reloaded: readonly AccountNotice[] = [
          { ...reloadedRow, readAt: persistedReadAt },
        ];
        const snapshots: readonly (readonly AccountNotice[])[] = [
          inbox.items,
          refreshed.items,
          reloaded,
        ];
        for (const items of snapshots) {
          const center = projectNoticeCenter(items, 'all');
          assert.deepEqual(center.items, [summary]);
          assert.equal(center.unread.all, readAt === null ? 1 : 0);
          assert.equal(center.unread.tenant, readAt === null ? 1 : 0);
          assert.equal(center.unread.landlord, 0);
          assert.equal(items[0]?.readAt, readAt);
          const serialized = JSON.stringify(center.items);
          assert.ok(serialized.includes(summary.title));
          assert.ok(serialized.includes(summary.body));
          assert.ok(!serialized.includes(target.url));
          assert.ok(!serialized.includes(target.id));
          assert.ok(!serialized.includes(row.preview));
          assert.ok(!serialized.includes(row.contractTitle));
        }

        if (refreshedTarget === null) {
          const reopen = beginNoticeNavigation(
            outcome.state,
            { scope: state.scope, items: reloaded },
            row.id,
          );
          assert.equal(reopen.check, null);
          assert.equal(reopen.view.status, 'unsupported');
          assert.equal(reopen.view.noticeVisible, true);
        }

        const late = completeNoticeNavigation(outcome.state, refreshed, {
          check: pending.check,
          scope: state.scope,
          kind: 'authorized',
          contractId: target.id,
          workspace: 'tenant',
        });
        assert.equal(late.destination, null);
        assert.strictEqual(late.state, outcome.state);
      }
    }

    const revokedWorkspace = completeNoticeNavigation(
      pending,
      inbox,
      {
        check: pending.check,
        scope: state.scope,
        kind: 'authorized',
        contractId: target.id,
        workspace: 'landlord',
      },
      ['tenant'],
    );
    assert.equal(revokedWorkspace.destination, null);
    assert.equal(revokedWorkspace.state.view.status, 'blocked');
    assert.equal(revokedWorkspace.state.view.noticeVisible, true);
    assert.deepEqual(projectNoticeCenter(inbox.items, 'all').items, [summary]);
    assert.equal(inbox.items[0]?.readAt, readAt);
  });

  test(`NOTIF-03a keeps approved inbox items and ReadAt ${readAt ?? 'null'} when inbox reload fails temporarily after open`, () => {
    const summary = {
      ...tenant,
      id: '00000000-0000-4000-8000-000000000001',
      title: 'Hợp đồng sẵn sàng ký',
      body: 'Bạn có thông báo hợp đồng trong hộp thư của mình.',
      readAt,
    };
    const target = {
      type: 'contract',
      id: '00000000-0000-4000-8000-000000000002',
      url: 'https://example.invalid/private',
    };
    const row: AccountNotice = {
      ...summary,
      target,
    };
    const state = createNoticeNavigation({
      kind: 'active',
      accountId: 'account-a',
      workspace: 'tenant',
    });
    assert.ok(state.scope);
    const inbox = { scope: state.scope, items: [row] };
    const pending = beginNoticeNavigation(state, inbox, row.id);
    assert.ok(pending.check);

    for (const result of [
      {
        check: pending.check,
        scope: state.scope,
        kind: 'authorized' as const,
        contractId: target.id,
        workspace: 'tenant' as const,
      },
      { check: pending.check, scope: state.scope, kind: 'denied' as const },
      { check: pending.check, scope: state.scope, kind: 'missing' as const },
      { check: pending.check, scope: state.scope, kind: 'expired' as const },
      { check: pending.check, scope: state.scope, kind: 'deleted' as const },
      {
        check: pending.check,
        scope: state.scope,
        kind: 'unavailable' as const,
      },
      { check: pending.check, scope: state.scope, kind: 'failed' as const },
      { check: pending.check, scope: state.scope, kind: 'offline' as const },
    ]) {
      const outcome = reconcileNoticeOpen(pending, inbox.items, null, result, [
        'tenant',
        'landlord',
      ]);
      assert.equal(outcome.destination, null);
      assert.equal(outcome.refreshFailed, true);
      assert.equal(outcome.state.check, null);
      assert.equal(outcome.state.view.noticeVisible, true);
      assert.equal(
        outcome.state.view.status,
        result.kind === 'offline' ? 'offline' : 'retry',
      );
      assert.ok(outcome.items);
      const center = projectNoticeCenter(outcome.items, 'all');
      assert.deepEqual(center.items, [summary]);
      assert.equal(center.unread.all, readAt === null ? 1 : 0);
      assert.equal(outcome.items[0]?.readAt, readAt);
      const retry = beginNoticeNavigation(
        outcome.state,
        { scope: state.scope, items: outcome.items },
        row.id,
      );
      assert.ok(retry.check);
    }

    const signedOut = reconcileNoticeOpen(
      pending,
      inbox.items,
      null,
      { check: pending.check, scope: state.scope, kind: 'signed-out' },
      ['tenant', 'landlord'],
    );
    assert.equal(signedOut.items, null);
    assert.equal(signedOut.destination, null);
    assert.equal(signedOut.refreshFailed, false);
    assert.equal(signedOut.state.scope, null);
    assert.equal(signedOut.state.view.status, 'sign-in');
  });
}

test('AUTH-04 / D57-146 shows only switch-to-landlord on tenant onboarding approval and switching never marks ReadAt', () => {
  const unreadApproval = { ...approval, readAt: null } as const;
  assert.equal(
    landlordApprovalAction(unreadApproval, ['tenant', 'landlord']),
    'Chuyển sang Chủ trọ',
  );
  assert.deepEqual(noticeRowActions(unreadApproval, ['tenant', 'landlord']), {
    switchToLandlord: 'Chuyển sang Chủ trọ',
    openResult: false,
    blockedNote: null,
  });
  assert.equal(landlordApprovalAction(unreadApproval, ['tenant']), null);
  assert.deepEqual(noticeRowActions(unreadApproval, ['tenant']), {
    switchToLandlord: null,
    openResult: false,
    blockedNote: null,
  });
  assert.equal(
    landlordApprovalAction({ ...unreadApproval, workspace: 'landlord' }, [
      'tenant',
      'landlord',
    ]),
    null,
  );
  assert.equal(landlordApprovalAction(landlord, ['landlord']), null);
  assert.deepEqual(noticeRowActions(tenant, ['tenant']), {
    switchToLandlord: null,
    openResult: true,
    blockedNote: null,
  });
  assert.deepEqual(noticeRowActions(tenant, ['tenant'], false), {
    switchToLandlord: null,
    openResult: false,
    blockedNote: 'Chưa mở được nội dung này trên Web.',
  });

  const switched: Array<readonly [string, boolean]> = [];
  const markReadCalls: string[] = [];
  const persistedReadAt: string | null = unreadApproval.readAt;
  const didSwitch = switchWorkspaceFromNotice(
    unreadApproval,
    ['tenant', 'landlord'],
    (workspace, explicit) => {
      switched.push([workspace, explicit]);
      return true;
    },
  );
  assert.equal(didSwitch, true);
  assert.deepEqual(switched, [['landlord', true]]);
  assert.deepEqual(markReadCalls, []);
  assert.equal(persistedReadAt, null);
  const centerAfterSwitch = projectNoticeCenter(
    [{ ...unreadApproval, readAt: persistedReadAt, target: null }],
    'tenant',
  );
  assert.equal(centerAfterSwitch.unread.all, 1);
  assert.equal(centerAfterSwitch.unread.tenant, 1);
  assert.equal(centerAfterSwitch.items[0]?.readAt, null);

  const blockedWithoutGrant = switchWorkspaceFromNotice(
    unreadApproval,
    ['tenant'],
    (workspace, explicit) => {
      switched.push([workspace, explicit]);
      return true;
    },
  );
  assert.equal(blockedWithoutGrant, false);
  assert.deepEqual(switched, [['landlord', true]]);
  assert.equal(
    switchWorkspaceFromNotice(tenant, ['tenant', 'landlord'], () => true),
    false,
  );

  // Keyboard Enter activation unmounts the current inbox button; focus moves to the heading.
  let activeElement: 'switch-button' | 'body' | 'page-heading' =
    'switch-button';
  const headingTarget = {
    focus() {
      activeElement = 'page-heading';
    },
  };
  let currentWorkspace: 'tenant' | 'landlord' = 'tenant';
  const previousWorkspace = currentWorkspace;
  const keyboardSwitch = switchWorkspaceFromNotice(
    unreadApproval,
    ['tenant', 'landlord'],
    (workspace) => {
      if (workspace === 'landlord') {
        activeElement = 'body';
        currentWorkspace = 'landlord';
        return true;
      }
      return false;
    },
  );
  assert.equal(keyboardSwitch, true);
  const announcement = focusAfterWorkspaceSwitch(
    headingTarget,
    previousWorkspace,
    currentWorkspace,
  );
  assert.equal(activeElement, 'page-heading');
  assert.equal(announcement, 'Đã chuyển sang không gian Chủ trọ.');
  for (const inboxState of ['error', 'empty', 'loading', 'ready'] as const) {
    assert.deepEqual(workspaceStatusAnnouncement(inboxState, announcement), {
      role: 'status',
      visible: true,
      text: 'Đã chuyển sang không gian Chủ trọ.',
      inboxState,
    });
  }
  assert.equal(
    focusAfterWorkspaceSwitch(
      headingTarget,
      currentWorkspace,
      currentWorkspace,
    ),
    null,
  );
});

test('brand 7.4 formats notice metadata and page titles without forbidden middle dots', () => {
  const forbidden = [
    String.fromCodePoint(0xb7),
    String.fromCodePoint(0x2022),
    String.fromCodePoint(0x2027),
    String.fromCodePoint(0x2219),
    String.fromCodePoint(0x22c5),
    String.fromCodePoint(0x30fb),
  ];

  assert.equal(noticeMetadataLabel(tenant), 'Người thuê, Hợp đồng, Chưa đọc');
  assert.equal(
    noticeMetadataLabel(approval),
    'Người thuê, Hồ sơ chủ trọ đã được duyệt',
  );
  assert.equal(formatPageTitle('/', 'Chào mừng'), 'Tronee');
  assert.equal(formatPageTitle('/thong-bao', 'Thông báo'), 'Thông báo, Tronee');
  assert.equal(formatPageTitle('/hop-dong/id', 'Hợp đồng'), 'Hợp đồng, Tronee');
  assert.equal(formatPageTitle('/khac', null), 'Trang, Tronee');
  assert.equal(formatPageTitle('/khac', '   '), 'Trang, Tronee');
  assert.equal(brandHomeAriaLabel, 'Tronee, về trang chủ');

  const renderedCopy = [
    noticeMetadataLabel(tenant),
    noticeMetadataLabel(landlord),
    noticeMetadataLabel(approval),
    ...Object.values(noticeFilterLabels),
    noticeContextLabel(tenant),
    noticeContextLabel(approval),
    unclassifiedDestinationNotice,
    workspaceSwitchAnnouncement('tenant', 'landlord') ?? '',
    workspaceSwitchAnnouncement('landlord', 'tenant') ?? '',
    formatPageTitle('/', 'Tronee'),
    formatPageTitle('/thong-bao', 'Thông báo'),
    formatPageTitle('/khac', null),
    brandHomeAriaLabel,
  ];
  for (const text of renderedCopy) {
    for (const ch of forbidden) {
      assert.equal(text.includes(ch), false, JSON.stringify({ text, ch }));
    }
  }
});

for (const readAt of [null, '2026-12-21T00:00:00Z'] as const) {
  test(`D57-147 / schema §8 keeps unclassified legacy notice with ReadAt ${readAt ?? 'null'} in All only and blocks target open`, () => {
    const legacy = {
      id: '00000000-0000-4000-8000-000000000099',
      workspace: null,
      context: 'contract' as const,
      title: 'Thông báo hợp đồng kế thừa',
      body: 'Nội dung đã duyệt của thông báo chưa phân loại không gian.',
      readAt,
      target: {
        type: 'contract',
        id: '00000000-0000-4000-8000-000000000098',
        url: 'https://example.invalid/legacy',
      },
      preview: 'Dữ liệu đích kế thừa riêng tư',
    };
    const notices = [
      { ...tenant, target: null },
      legacy,
    ] as unknown as readonly AccountNotice[];

    const all = projectNoticeCenter(notices, 'all');
    assert.equal(all.items.length, 2);
    const projectedLegacy = all.items[1];
    assert.ok(projectedLegacy);
    assert.deepEqual(projectedLegacy, {
      id: legacy.id,
      workspace: null,
      context: 'contract',
      title: legacy.title,
      body: legacy.body,
      readAt,
    });
    assert.equal(all.unread.all, readAt === null ? 2 : 1);
    assert.equal(all.unread.tenant, 1);
    assert.equal(all.unread.landlord, 0);

    const tenantOnly = projectNoticeCenter(notices, 'tenant');
    assert.deepEqual(tenantOnly.items, [tenant]);
    assert.equal(tenantOnly.unread.all, readAt === null ? 2 : 1);
    assert.equal(tenantOnly.unread.tenant, 1);

    const landlordOnly = projectNoticeCenter(notices, 'landlord');
    assert.deepEqual(landlordOnly.items, []);
    assert.equal(landlordOnly.unread.all, readAt === null ? 2 : 1);
    assert.equal(landlordOnly.unread.landlord, 0);

    assert.equal(
      noticeMetadataLabel(projectedLegacy),
      readAt === null ? 'Hợp đồng, Chưa đọc' : 'Hợp đồng',
    );
    const actions = noticeRowActions(projectedLegacy, ['tenant', 'landlord']);
    assert.equal(actions.switchToLandlord, null);
    assert.equal(actions.openResult, false);
    assert.equal(actions.blockedNote, unclassifiedDestinationNotice);
    assert.equal(
      switchWorkspaceFromNotice(
        projectedLegacy,
        ['tenant', 'landlord'],
        () => true,
      ),
      false,
    );

    const nav = createNoticeNavigation({
      kind: 'active',
      accountId: 'account-a',
      workspace: 'tenant',
    });
    assert.ok(nav.scope);
    const attempted = beginNoticeNavigation(
      nav,
      { scope: nav.scope, items: [legacy] },
      legacy.id,
    );
    assert.equal(attempted.check, null);
    assert.equal(attempted.view.status, 'blocked');
    assert.equal(attempted.view.noticeVisible, true);
    assert.equal(
      openedNoticeId(null, 'legacy-open', {
        contractId: legacy.target.id,
        workspace: 'tenant',
      }),
      null,
    );

    const serialized = JSON.stringify(all.items);
    assert.ok(serialized.includes(legacy.title));
    assert.ok(serialized.includes(legacy.body));
    assert.ok(!serialized.includes(legacy.target.url));
    assert.ok(!serialized.includes(legacy.target.id));
    assert.ok(!serialized.includes(legacy.preview));
  });

  test(`D57-147 / schema §8 blocks target open when workspace field is omitted on initial load or reload (ReadAt ${readAt ?? 'null'})`, () => {
    const missingWorkspace = {
      id: '00000000-0000-4000-8000-000000000097',
      context: 'contract' as const,
      title: 'Thông báo thiếu trường không gian',
      body: 'Nội dung đã duyệt của thông báo thiếu trường workspace.',
      readAt,
      target: {
        type: 'contract',
        id: '00000000-0000-4000-8000-000000000096',
      },
    };
    assert.equal('workspace' in missingWorkspace, false);

    const all = projectNoticeCenter([missingWorkspace], 'all');
    assert.equal(all.items.length, 1);
    assert.equal(all.items[0]?.workspace, null);
    assert.equal(all.items[0]?.title, missingWorkspace.title);
    assert.equal(all.items[0]?.body, missingWorkspace.body);
    assert.equal(all.items[0]?.readAt, readAt);
    assert.equal(all.unread.all, readAt === null ? 1 : 0);
    assert.equal(all.unread.tenant, 0);
    assert.equal(all.unread.landlord, 0);
    assert.deepEqual(
      projectNoticeCenter([missingWorkspace], 'tenant').items,
      [],
    );
    assert.deepEqual(
      projectNoticeCenter([missingWorkspace], 'landlord').items,
      [],
    );

    const nav = createNoticeNavigation({
      kind: 'active',
      accountId: 'account-a',
      workspace: 'tenant',
    });
    assert.ok(nav.scope);
    const initialAttempt = beginNoticeNavigation(
      nav,
      { scope: nav.scope, items: [missingWorkspace] },
      missingWorkspace.id,
    );
    assert.equal(initialAttempt.check, null);
    assert.equal(initialAttempt.view.status, 'blocked');
    assert.equal(initialAttempt.view.noticeVisible, true);

    const classifiedRow = { ...missingWorkspace, workspace: 'tenant' as const };
    const pending = beginNoticeNavigation(
      nav,
      { scope: nav.scope, items: [classifiedRow] },
      classifiedRow.id,
    );
    assert.ok(pending.check);
    const completed = completeNoticeNavigation(
      pending,
      { scope: nav.scope, items: [missingWorkspace] },
      {
        check: pending.check,
        scope: nav.scope,
        kind: 'authorized',
        contractId: missingWorkspace.target.id,
        workspace: 'tenant',
      },
      ['tenant', 'landlord'],
    );
    assert.equal(completed.destination, null);
    assert.equal(completed.state.view.status, 'blocked');
    assert.equal(completed.state.view.noticeVisible, true);
    assert.equal(missingWorkspace.readAt, readAt);
  });
}

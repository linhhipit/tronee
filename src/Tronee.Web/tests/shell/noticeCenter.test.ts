import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  noticeContextLabel,
  noticeFilterLabels,
  noticeMetadataLabel,
  projectNoticeCenter,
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
  ...landlord,
  id: 'approval',
  context: 'landlord-approved',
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
  assert.deepEqual(projectNoticeCenter(notices, 'tenant').items, [tenant]);
  const owner = projectNoticeCenter(notices, 'landlord');
  assert.deepEqual(owner.items, [landlord, approval]);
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
}

test('D57-146 exposes an explicit approval action only with a landlord grant', () => {
  assert.equal(
    landlordApprovalAction(approval, ['tenant', 'landlord']),
    'Chuyển sang Chủ trọ',
  );
  assert.equal(landlordApprovalAction(approval, ['tenant']), null);
  assert.equal(landlordApprovalAction(landlord, ['landlord']), null);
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
    'Chủ trọ, Hồ sơ chủ trọ đã được duyệt',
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

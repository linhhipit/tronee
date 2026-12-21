import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  beginNoticeNavigation,
  cancelNoticeNavigation,
  completeNoticeNavigation,
  createNoticeNavigation,
  openedNoticeId,
  retainPendingNotice,
  type ContractCheckResult,
  type NoticeInbox,
} from '../../src/shell/noticeNavigation.ts';

const noticeId = '00000000-0000-4000-8000-000000000001';
const contractId = '00000000-0000-4000-8000-000000000002';
const otherId = '00000000-0000-4000-8000-000000000003';
const contractHint = { type: 'contract', id: contractId };

function inboxFor(
  accountId = 'account-a',
  workspace: 'tenant' | 'landlord' = 'tenant',
) {
  const current = createNoticeNavigation({
    kind: 'active',
    accountId,
    workspace,
  });
  assert.ok(current.scope);
  const inbox: NoticeInbox = {
    scope: current.scope,
    items: [
      {
        id: noticeId,
        workspace: current.scope.workspace,
        target: contractHint,
      },
    ],
  };
  return { current, inbox };
}

function pendingCheck(accountId?: string, workspace?: 'tenant' | 'landlord') {
  const { current, inbox } = inboxFor(accountId, workspace);
  const pending = beginNoticeNavigation(current, inbox, noticeId);
  assert.ok(pending.check);

  const allowed = {
    check: pending.check,
    scope: inbox.scope,
    kind: 'authorized',
    contractId,
    workspace: inbox.scope.workspace,
  } satisfies ContractCheckResult;

  return { current, inbox, pending, allowed };
}

test('NOTIF-03 checks current contract access on selection from S17', () => {
  const { inbox, pending, allowed } = pendingCheck();
  assert.deepEqual(pending.view, {
    status: 'checking',
    label: 'Đang kiểm tra quyền truy cập',
    noticeVisible: true,
  });
  assert.equal(pending.check?.contractId, contractId);

  const opened = completeNoticeNavigation(pending, inbox, allowed);
  assert.deepEqual(opened.destination, {
    screen: 'contract',
    workspace: 'tenant',
    contractId,
  });
  assert.equal(opened.state.view.status, 'open');
  assert.equal(opened.state.check, null);
  const { inbox: previousInbox } = inboxFor();
  const afterStaleSelection = beginNoticeNavigation(
    opened.state,
    previousInbox,
    noticeId,
  );
  assert.strictEqual(afterStaleSelection, opened.state);
  assert.deepEqual(
    completeNoticeNavigation(afterStaleSelection, inbox, allowed),
    { state: opened.state, destination: null },
  );
});

test('a landlord who rents opens S12 through the verified tenant relationship', () => {
  const landlordAccount = 'account-landlord-who-rents';
  const { inbox, pending, allowed } = pendingCheck(landlordAccount, 'tenant');

  const ownRent = completeNoticeNavigation(pending, inbox, allowed);
  assert.equal(ownRent.destination?.workspace, 'tenant');

  const {
    inbox: ownerInbox,
    pending: ownerPending,
    allowed: ownerAllowed,
  } = pendingCheck(landlordAccount, 'landlord');
  assert.equal(
    completeNoticeNavigation(ownerPending, ownerInbox, ownerAllowed).destination
      ?.workspace,
    'landlord',
  );
  const borrowed = completeNoticeNavigation(pending, inbox, {
    ...allowed,
    workspace: 'landlord',
  });
  assert.equal(borrowed.destination, null);
  assert.equal(borrowed.state.view.status, 'blocked');
});

test('revoked access and a removed contract keep the notice and give identical safe S40 feedback', () => {
  const { inbox, pending, allowed } = pendingCheck();

  for (const kind of ['denied', 'missing'] as const) {
    const blocked = completeNoticeNavigation(pending, inbox, {
      ...allowed,
      kind,
    });
    assert.equal(blocked.destination, null);
    assert.equal(blocked.state.check, null);
    assert.deepEqual(blocked.state.view, {
      status: kind === 'denied' ? 'blocked' : 'unavailable',
      label: 'Không thể mở nội dung này',
      noticeVisible: true,
    });
  }
});

for (const [statusCode, kind] of [
  [403, 'denied'],
  [404, 'missing'],
] as const) {
  test(`NOTIF-03 preserves the completed ${statusCode} view after a stale inbox selection`, () => {
    const previous = pendingCheck();
    const { inbox, pending, allowed } = pendingCheck();
    const blocked = completeNoticeNavigation(pending, inbox, {
      ...allowed,
      kind,
    });

    const afterStaleSelection = beginNoticeNavigation(
      blocked.state,
      previous.inbox,
      noticeId,
    );

    assert.strictEqual(afterStaleSelection, blocked.state);
    assert.equal(afterStaleSelection.check, null);
    assert.deepEqual(afterStaleSelection.view, {
      status: kind === 'denied' ? 'blocked' : 'unavailable',
      label: 'Không thể mở nội dung này',
      noticeVisible: true,
    });
    assert.equal(blocked.destination, null);
    assert.equal(
      completeNoticeNavigation(afterStaleSelection, inbox, previous.allowed)
        .destination,
      null,
    );
    assert.equal(
      completeNoticeNavigation(afterStaleSelection, inbox, allowed).destination,
      null,
    );
  });
}

test('a lost session clears the previous notice and requires authentication', () => {
  const { inbox, pending, allowed } = pendingCheck();
  const expired = completeNoticeNavigation(pending, inbox, {
    ...allowed,
    kind: 'signed-out',
  });
  assert.equal(expired.destination, null);
  assert.deepEqual(expired.state.view, {
    status: 'sign-in',
    label: 'Đăng nhập lại để tiếp tục',
    noticeVisible: false,
  });
  assert.equal(
    beginNoticeNavigation(expired.state, inbox, noticeId).check,
    null,
  );

  const unknown = createNoticeNavigation({ kind: 'unresolved' });
  assert.equal(
    beginNoticeNavigation(unknown, inbox, noticeId).view.status,
    'unverified',
  );
  assert.equal(
    beginNoticeNavigation(unknown, inbox, noticeId).view.noticeVisible,
    false,
  );
});

test('unverified responses and partner data for another target or scope cannot open S12', () => {
  const { inbox, pending, allowed } = pendingCheck();
  const { inbox: otherAccount } = inboxFor('account-b');
  const { inbox: otherSession } = inboxFor();

  const results: ContractCheckResult[] = [
    { ...allowed, kind: 'unknown' },
    { ...allowed, contractId: otherId },
    { ...allowed, contractId: undefined },
    { ...allowed, scope: otherAccount.scope },
    { ...allowed, scope: otherSession.scope },
  ];
  for (const result of results) {
    const blocked = completeNoticeNavigation(pending, inbox, result);
    assert.equal(blocked.destination, null);
    assert.equal(blocked.state.check, null);
    assert.equal(blocked.state.view.status, 'unverified');
    assert.equal(blocked.state.view.noticeVisible, true);
  }
});

test('a retry requires a new check and discards an earlier result', () => {
  const { inbox, pending, allowed } = pendingCheck();
  const interrupted = completeNoticeNavigation(pending, inbox, {
    ...allowed,
    kind: 'failed',
  });
  assert.equal(interrupted.destination, null);
  assert.equal(interrupted.state.view.status, 'retry');
  assert.equal(interrupted.state.view.noticeVisible, true);

  const retry = beginNoticeNavigation(interrupted.state, inbox, noticeId);
  assert.ok(retry.check);
  assert.notStrictEqual(retry.check, allowed.check);
  assert.deepEqual(completeNoticeNavigation(retry, inbox, allowed), {
    state: retry,
    destination: null,
  });
  assert.equal(
    completeNoticeNavigation(retry, inbox, { ...allowed, check: retry.check })
      .destination?.contractId,
    contractId,
  );
});

test('a new open or a return to S17 invalidates an outstanding check', () => {
  const { inbox, pending, allowed } = pendingCheck();
  const newer = beginNoticeNavigation(pending, inbox, noticeId);
  assert.notStrictEqual(newer.check, allowed.check);
  assert.strictEqual(
    completeNoticeNavigation(newer, inbox, allowed).state,
    newer,
  );
  assert.equal(
    completeNoticeNavigation(newer, inbox, allowed).destination,
    null,
  );

  const returned = cancelNoticeNavigation(pending);
  assert.equal(returned.view.status, 'idle');
  assert.equal(returned.scope, inbox.scope);
  assert.equal(
    completeNoticeNavigation(returned, inbox, allowed).destination,
    null,
  );
});

test('late responses after changing account, workspace, or logging in again are ignored', () => {
  const { inbox, allowed } = pendingCheck();
  const nextContexts = [
    pendingCheck('account-b'),
    pendingCheck('account-a', 'landlord'),
    pendingCheck('account-a'),
  ];
  for (const next of nextContexts) {
    const staleInbox = beginNoticeNavigation(next.current, inbox, noticeId);
    assert.strictEqual(staleInbox, next.current);

    const expired = completeNoticeNavigation(next.pending, next.inbox, allowed);
    assert.strictEqual(expired.state, next.pending);
    assert.equal(expired.destination, null);
  }
});

for (const { transition, accountId, workspace } of [
  {
    transition: 'renewing the session',
    accountId: 'account-a',
    workspace: 'tenant',
  },
  {
    transition: 'changing account',
    accountId: 'account-b',
    workspace: 'tenant',
  },
  {
    transition: 'changing workspace',
    accountId: 'account-a',
    workspace: 'landlord',
  },
] as const) {
  test(`stale inbox selection preserves the current check after ${transition}`, () => {
    const previous = pendingCheck();
    const current = pendingCheck(accountId, workspace);
    const pending = beginNoticeNavigation(
      current.pending,
      previous.inbox,
      noticeId,
    );
    assert.strictEqual(pending, current.pending);

    const late = completeNoticeNavigation(
      pending,
      current.inbox,
      previous.allowed,
    );
    assert.strictEqual(late.state, pending);
    assert.equal(late.destination, null);

    const opened = completeNoticeNavigation(
      late.state,
      current.inbox,
      current.allowed,
    );
    assert.deepEqual(opened.destination, {
      screen: 'contract',
      workspace: current.inbox.scope.workspace,
      contractId,
    });
    assert.equal(opened.state.view.status, 'open');
    assert.equal(opened.state.check, null);
    assert.equal(
      completeNoticeNavigation(opened.state, current.inbox, current.allowed)
        .destination,
      null,
    );
  });
}

test('a null inbox on selection clears a pending check', () => {
  const { inbox, pending, allowed } = pendingCheck();
  const cleared = beginNoticeNavigation(pending, null, noticeId);
  assert.equal(cleared.check, null);
  assert.equal(cleared.view.status, 'unverified');
  assert.equal(cleared.view.noticeVisible, false);
  assert.equal(
    completeNoticeNavigation(cleared, inbox, allowed).destination,
    null,
  );
});

test('the inbox must still authorize the original notice when the check completes', () => {
  const { inbox, pending, allowed } = pendingCheck();
  const removedNotice = { ...inbox, items: [] };
  const changedHint = {
    ...inbox,
    items: [
      {
        id: noticeId,
        workspace: inbox.scope.workspace,
        target: { ...contractHint, id: otherId },
      },
    ],
  };

  const { inbox: staleInbox } = inboxFor();
  for (const updated of [null, staleInbox, removedNotice]) {
    const blocked = completeNoticeNavigation(pending, updated, allowed);
    assert.equal(blocked.destination, null);
    assert.equal(blocked.state.view.noticeVisible, false);
    assert.equal(blocked.state.check, null);
  }
  const changed = completeNoticeNavigation(pending, changedHint, allowed);
  assert.equal(changed.destination, null);
  assert.equal(changed.state.view.noticeVisible, true);
  assert.equal(changed.state.view.status, 'unverified');
});

test('an unlisted push ID and invalid selection cannot start a check', () => {
  const { current, inbox } = inboxFor();
  const push = {
    id: otherId,
    target: contractHint,
    url: 'https://example.invalid/private',
  };
  for (const id of [push.id, push.url]) {
    const result = beginNoticeNavigation(current, inbox, id);
    assert.equal(result.check, null);
    assert.equal(result.view.noticeVisible, false);
  }
});

test('unknown and malformed hints stay in S17 without target details', () => {
  const { current, inbox } = inboxFor();
  for (const target of [
    null,
    contractId,
    { type: 'other', id: contractId },
    { type: 'contract', id: 'https://example.invalid/private' },
    { type: 'contract', id: contractId + '\n' },
  ]) {
    const projected = {
      ...inbox,
      items: [{ id: noticeId, workspace: inbox.scope.workspace, target }],
    };
    const blocked = beginNoticeNavigation(current, projected, noticeId);
    assert.equal(blocked.check, null);
    assert.deepEqual(blocked.view, {
      status: 'unsupported',
      label: 'Liên kết này không khả dụng',
      noticeVisible: true,
    });
  }
});

test('extra URL fields on authorized sources are never used as navigation destinations', () => {
  const { current, inbox, allowed } = pendingCheck();
  const url = 'https://example.invalid/private';
  const projected = {
    ...inbox,
    items: [
      {
        id: noticeId,
        workspace: inbox.scope.workspace,
        target: { ...contractHint, url },
      },
    ],
  };
  const pending = beginNoticeNavigation(current, projected, noticeId);
  assert.ok(pending.check);

  const result = { ...allowed, check: pending.check, url };
  assert.deepEqual(
    completeNoticeNavigation(pending, projected, result).destination,
    {
      screen: 'contract',
      workspace: 'tenant',
      contractId,
    },
  );
});

test('D57-147 opens an authorized target in another allowed workspace after a fresh record and inbox read', () => {
  const { inbox, pending, allowed } = pendingCheck();
  const otherWorkspace = { ...allowed, workspace: 'landlord' } as const;
  const opened = completeNoticeNavigation(pending, inbox, otherWorkspace, [
    'tenant',
    'landlord',
  ]);
  assert.equal(opened.state.view.status, 'open');
  assert.equal(opened.destination?.workspace, 'landlord');

  const revoked = completeNoticeNavigation(pending, inbox, otherWorkspace, [
    'tenant',
  ]);
  assert.equal(revoked.state.view.status, 'blocked');
  assert.equal(revoked.destination, null);
});

test('D57-147 distinguishes authorized tombstones, expiry, loss of access and unavailable data', () => {
  const { inbox, pending, allowed } = pendingCheck();
  for (const [kind, status] of [
    ['expired', 'expired'],
    ['deleted', 'deleted'],
    ['denied', 'blocked'],
    ['missing', 'unavailable'],
    ['unavailable', 'unavailable'],
    ['offline', 'offline'],
  ] as const) {
    const result = completeNoticeNavigation(pending, inbox, {
      ...allowed,
      kind,
    });
    assert.equal(result.state.view.status, status);
    assert.equal(result.state.view.noticeVisible, true);
    assert.equal(result.destination, null);
  }
});

test('D57-147 acknowledges only the route that just rendered the same authorized destination', () => {
  const record = { contractId, workspace: 'tenant' } as const;
  const pending = {
    ...record,
    screen: 'contract',
    noticeId,
    navigationId: 'open-a',
  } as const;
  assert.equal(openedNoticeId(pending, 'open-a', record), noticeId);
  assert.equal(openedNoticeId(null, 'open-a', record), null);
  assert.equal(openedNoticeId(pending, 'open-b', record), null);
  assert.equal(
    openedNoticeId(pending, 'open-a', { ...record, contractId: otherId }),
    null,
  );
  assert.equal(
    openedNoticeId(pending, 'open-a', { ...record, workspace: 'landlord' }),
    null,
  );
});

test('NOTIF-06 retains pending notice link across transient retry/offline failures and clears it on terminal errors', () => {
  const record = { contractId, workspace: 'tenant' } as const;
  const pending = {
    ...record,
    screen: 'contract',
    noticeId,
    navigationId: 'open-retry',
  } as const;

  for (const transient of ['retry', 'offline'] as const) {
    const retained = retainPendingNotice(pending, transient);
    assert.strictEqual(retained, pending);
    assert.equal(openedNoticeId(retained, 'open-retry', record), noticeId);
  }

  for (const terminal of [
    'blocked',
    'unavailable',
    'expired',
    'deleted',
    'sign-in',
    'unverified',
  ] as const) {
    const cleared = retainPendingNotice(pending, terminal);
    assert.equal(cleared, null);
    assert.equal(openedNoticeId(cleared, 'open-retry', record), null);
  }
});

test('D57-147 blocks notices whose workspace field is missing, null, undefined or unrecognized on initial load and reload', () => {
  const { current, inbox, pending, allowed } = pendingCheck();
  const unclassifiedItems: readonly NoticeInbox['items'][number][] = [
    { id: noticeId, target: contractHint },
    { id: noticeId, workspace: undefined, target: contractHint },
    { id: noticeId, workspace: null, target: contractHint },
    { id: noticeId, workspace: '', target: contractHint },
    { id: noticeId, workspace: 'admin', target: contractHint },
  ];
  for (const item of unclassifiedItems) {
    const start = beginNoticeNavigation(
      current,
      { scope: inbox.scope, items: [item] },
      noticeId,
    );
    assert.equal(start.check, null);
    assert.equal(start.view.status, 'blocked');
    assert.equal(start.view.noticeVisible, true);

    const finish = completeNoticeNavigation(
      pending,
      { scope: inbox.scope, items: [item] },
      allowed,
      ['tenant', 'landlord'],
    );
    assert.equal(finish.destination, null);
    assert.equal(finish.state.view.status, 'blocked');
    assert.equal(finish.state.view.noticeVisible, true);
  }
});

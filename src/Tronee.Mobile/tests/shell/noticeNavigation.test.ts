import assert from "node:assert/strict";
import test from "node:test";

import {
  beginNoticeNavigation,
  completeNoticeNavigation,
  createNoticeNavigation,
  enterNoticeInbox,
  getNoticeNavigationView,
  getPendingNoticeCheck,
  recheckNoticeDestination,
  type NoticeInbox,
} from "../../src/shell/noticeNavigation.ts";

const noticeId = "00000000-0000-4000-8000-000000000001";
const contractId = "00000000-0000-4000-8000-000000000002";
const otherContractId = "00000000-0000-4000-8000-000000000003";
const summary = { title: "Thông báo cũ", body: "Có cập nhật về việc thuê." };
const tenantContext = {
  accountId: "account-landlord-who-rents",
  sessionEpoch: 1,
  workspace: "tenant",
} as const;
const landlordContext = { ...tenantContext, workspace: "landlord" } as const;

function draft(
  context: Parameters<typeof createNoticeNavigation>[0] = tenantContext,
) {
  const state = createNoticeNavigation(context);
  assert.ok(state.scope);
  const inbox: NoticeInbox = {
    scope: state.scope,
    items: [
      {
        id: noticeId,
        workspace: state.scope.workspace,
        target: { type: "contract", id: contractId },
        summary,
      },
    ],
  };
  return { state, inbox };
}

function select(
  context: Parameters<typeof createNoticeNavigation>[0] = tenantContext,
) {
  const { state, inbox } = draft(context);
  const checking = beginNoticeNavigation(state, inbox, noticeId);
  const check = getPendingNoticeCheck(checking);
  assert.ok(check);
  const allowed = {
    status: 200,
    relationship: inbox.scope.workspace,
    scope: inbox.scope,
    contractId,
  } as const;
  return { checking, check, inbox, allowed };
}

test("NOTIF-03 selection from S17 starts a current access check", () => {
  const { checking, check } = select();
  assert.deepEqual(getNoticeNavigationView(checking), {
    screen: "S17",
    status: "checking",
    label: "Đang kiểm tra quyền truy cập",
    notice: summary,
    workspace: "tenant",
    workspaceLabel: "Người thuê",
    canGoBack: true,
    canRetry: false,
  });
  assert.equal(check.contractId, contractId);
});

test("NOTIF-03 keeps the old notice when access was revoked or the record disappeared", () => {
  const { checking, check, inbox, allowed } = select();
  for (const status of [403, 404] as const) {
    const blocked = completeNoticeNavigation(checking, inbox, check, {
      ...allowed,
      status,
    });
    assert.deepEqual(getNoticeNavigationView(blocked), {
      screen: "S17",
      status: "blocked",
      label: "Không thể mở mục này",
      notice: summary,
      workspace: "tenant",
      workspaceLabel: "Người thuê",
      canGoBack: true,
      canRetry: false,
    });
    assert.equal(getPendingNoticeCheck(blocked), null);
  }
});

test("Q15 an account with a landlord workspace can read its own rental contract as tenant", () => {
  const { checking, check, inbox, allowed } = select(tenantContext);
  const open = completeNoticeNavigation(checking, inbox, check, allowed);
  assert.deepEqual(getNoticeNavigationView(open), {
    status: "open",
    screen: "S12",
    label: "Hợp đồng",
    destination: { contractId, workspace: "tenant" },
    canGoBack: true,
  });

  const landlord = select(landlordContext);
  for (const [relationship, expected] of [
    ["tenant", "unavailable"],
    ["landlord", "open"],
  ] as const) {
    const resolved = completeNoticeNavigation(
      landlord.checking,
      landlord.inbox,
      landlord.check,
      {
        ...landlord.allowed,
        relationship,
      },
    );
    assert.equal(getNoticeNavigationView(resolved).status, expected);
  }
});

test("Q15 only same-contract, same-scope and same-request evidence can open the target", () => {
  const { checking, check, inbox, allowed } = select();
  const staleScope = draft().inbox.scope;
  for (const result of [
    null,
    { ...allowed, contractId: otherContractId },
    { ...allowed, scope: staleScope },
    { ...allowed, relationship: "landlord" as const },
  ]) {
    const unresolved = completeNoticeNavigation(checking, inbox, check, result);
    const view = getNoticeNavigationView(unresolved);
    assert.equal(view.status, "unavailable");
    assert.equal("destination" in view, false);
  }

  assert.equal(
    completeNoticeNavigation(checking, inbox, { ...check }, allowed),
    checking,
  );
});

test("the current inbox remains the source after a push and ignores arbitrary URLs and kinds", () => {
  const { state, inbox } = draft();
  assert.equal(enterNoticeInbox(state), state);
  assert.equal(beginNoticeNavigation(state, inbox, otherContractId), state);
  for (const target of [
    null,
    { type: "invoice", id: contractId },
    { type: "contract", id: "https://example.invalid/private" },
    { type: "https://example.invalid/private", id: contractId },
  ]) {
    const invalid = beginNoticeNavigation(
      state,
      {
        ...inbox,
        items: [
          { id: noticeId, workspace: inbox.scope.workspace, target, summary },
        ],
      },
      noticeId,
    );
    assert.equal(getPendingNoticeCheck(invalid), null);
    assert.equal(getNoticeNavigationView(invalid).status, "blocked");
    assert.equal("destination" in getNoticeNavigationView(invalid), false);
  }

  const withExtraUrl = beginNoticeNavigation(
    state,
    {
      ...inbox,
      items: [
        {
          id: noticeId,
          workspace: inbox.scope.workspace,
          target: {
            type: "contract",
            id: contractId,
            url: "https://example.invalid/private",
          },
        },
      ],
    },
    noticeId,
  );
  const check = getPendingNoticeCheck(withExtraUrl);
  assert.ok(check);
  assert.deepEqual(check, {
    scope: inbox.scope,
    contractId,
    workspace: "tenant",
  });
});

test("a signed-out entry or expired session hides both the notice and the destination", () => {
  const { checking, inbox, check, allowed } = select();
  const expired = completeNoticeNavigation(checking, inbox, check, {
    ...allowed,
    status: 401,
  });
  for (const state of [createNoticeNavigation(null), expired]) {
    assert.equal(beginNoticeNavigation(state, inbox, noticeId), state);
    assert.deepEqual(getNoticeNavigationView(state), {
      status: "sign-in",
      label: "Đăng nhập lại để xem thông báo",
      canGoBack: false,
    });
  }
});

test("switching account, session or workspace drops old inbox and late check results", () => {
  const previous = select();
  for (const context of [
    { ...tenantContext, accountId: "account-b" },
    { ...tenantContext, sessionEpoch: 2 },
    landlordContext,
    tenantContext,
  ]) {
    const current = select(context);
    assert.equal(
      beginNoticeNavigation(current.checking, previous.inbox, noticeId),
      current.checking,
    );
    assert.equal(
      completeNoticeNavigation(
        current.checking,
        current.inbox,
        previous.check,
        previous.allowed,
      ),
      current.checking,
    );
    assert.equal(getNoticeNavigationView(current.checking).status, "checking");
    assert.equal(
      getNoticeNavigationView(
        completeNoticeNavigation(
          current.checking,
          current.inbox,
          current.check,
          current.allowed,
        ),
      ).status,
      "open",
    );
  }
});

test("foreground rechecks S12 and retry after offline uses a new check", () => {
  const { checking, check, inbox, allowed } = select();
  const open = completeNoticeNavigation(checking, inbox, check, allowed);
  const foreground = recheckNoticeDestination(open);
  assert.equal(getNoticeNavigationView(foreground).status, "checking");
  assert.equal("destination" in getNoticeNavigationView(foreground), false);
  assert.equal(
    completeNoticeNavigation(foreground, inbox, check, allowed),
    foreground,
  );
  const foregroundCheck = getPendingNoticeCheck(foreground);
  assert.ok(foregroundCheck);

  const offline = completeNoticeNavigation(foreground, inbox, foregroundCheck, {
    ...allowed,
    status: "offline",
  });
  assert.deepEqual(getNoticeNavigationView(offline), {
    screen: "S17",
    status: "offline",
    label: "Mất kết nối. Hãy kết nối lại và thử lại.",
    notice: summary,
    workspace: "tenant",
    workspaceLabel: "Người thuê",
    canGoBack: true,
    canRetry: true,
  });
  const retry = recheckNoticeDestination(offline);
  const retryCheck = getPendingNoticeCheck(retry);
  assert.ok(retryCheck);
  assert.notEqual(retryCheck, foregroundCheck);
  assert.equal(
    getNoticeNavigationView(
      completeNoticeNavigation(retry, inbox, retryCheck, {
        ...allowed,
        status: 403,
      }),
    ).status,
    "blocked",
  );
});

for (const back of ["Android system Back", "iOS stack Back"] as const) {
  test(`${back} returns to S17 and drops pending results`, () => {
    const { checking, check, inbox, allowed } = select();
    const open = completeNoticeNavigation(checking, inbox, check, allowed);
    for (const state of [checking, open]) {
      const atInbox = enterNoticeInbox(state);
      assert.deepEqual(getNoticeNavigationView(atInbox), {
        screen: "S17",
        status: "inbox",
        label: "Thông báo",
        canGoBack: false,
      });
      assert.equal(
        completeNoticeNavigation(atInbox, inbox, check, allowed),
        atInbox,
      );
      assert.equal(enterNoticeInbox(atInbox), atInbox);
    }
  });
}

test("a refreshed inbox can remove a notice or replace its hint during a check", () => {
  const { checking, check, inbox, allowed } = select();
  for (const freshInbox of [null, { ...inbox, items: [] }]) {
    const closed = completeNoticeNavigation(
      checking,
      freshInbox,
      check,
      allowed,
    );
    assert.equal(getNoticeNavigationView(closed).status, "inbox");
  }
  const refreshed = {
    ...inbox,
    items: [
      {
        id: noticeId,
        workspace: inbox.scope.workspace,
        target: { type: "contract", id: otherContractId },
        summary,
      },
    ],
  };
  const view = getNoticeNavigationView(
    completeNoticeNavigation(checking, refreshed, check, allowed),
  );
  assert.equal(view.status, "unavailable");
  assert.equal("destination" in view, false);
});

import assert from "node:assert/strict";
import test from "node:test";

import {
  createMobileShell,
  getMobileShellView,
  updateMobileShell as update,
  type MobileShellProjection,
  type MobileShellState,
} from "../../src/shell/navigation.ts";
import {
  getNoticeNavigationView,
  getPendingNoticeCheck,
  type NoticeInbox,
} from "../../src/shell/noticeNavigation.ts";

const projection = {
  capabilities: ["LANDLORD"],
  permissions: { landlord: ["contract.read"], tenant: ["rental.read"] },
} satisfies MobileShellProjection;
const noticeId = "notice-1";
const contractId = "00000000-0000-4000-8000-000000000002";
const summary = { title: "Thông báo cũ", body: "Có cập nhật về hợp đồng." };

function changeSession(state: MobileShellState, accountId: string | null) {
  return update(state, { type: "session-changed", accountId });
}

function resolveAccess(
  state: MobileShellState,
  access: MobileShellProjection = projection,
) {
  assert.equal(state.access.status, "checking");
  return update(state, {
    type: "access-resolved",
    request: state.access.request,
    projection: access,
    rememberedMode: "landlord",
  });
}

function startNotice(state: MobileShellState) {
  const scope = state.notices?.scope;
  assert.ok(scope, "The active workspace must have its own inbox scope");
  const inbox: NoticeInbox = {
    scope,
    items: [
      {
        id: noticeId,
        workspace: scope.workspace,
        target: { type: "contract", id: contractId },
        summary,
      },
    ],
  };
  const checking = update(state, { type: "open-notice", inbox, noticeId });
  const check = getPendingNoticeCheck(checking.notices);
  assert.ok(check);
  const complete = {
    type: "notice-resolved",
    inbox,
    check,
    result: { status: 200, contractId, scope, relationship: scope.workspace },
  } as const;
  return { checking, inbox, complete };
}

function recheckOpenNotice(started: ReturnType<typeof startNotice>) {
  const opened = update(started.checking, started.complete);
  assert.equal(getNoticeNavigationView(opened.notices).status, "open");

  const checking = update(opened, { type: "recheck-notice" });
  const check = getPendingNoticeCheck(checking.notices);
  assert.ok(check);
  assert.notEqual(check, started.complete.check);
  assert.equal(
    "destination" in getNoticeNavigationView(checking.notices),
    false,
  );
  return { checking, complete: { ...started.complete, check } };
}

function assertIgnoresLateRead(
  state: MobileShellState,
  complete: ReturnType<typeof startNotice>["complete"],
) {
  assert.equal(update(state, complete), state, "stale 200 must not open S12");
  const expired = {
    ...complete,
    result: { ...complete.result, status: 401 },
  } as const;
  assert.equal(update(state, expired), state, "stale 401 must not sign out");
}

test("NOTIF-03 discards the old inbox and pending read through A to B to A", () => {
  const first = startNotice(
    resolveAccess(changeSession(createMobileShell(), "a")),
  );
  const changing = changeSession(first.checking, "b");
  assert.equal(changing.notices.scope, null);
  assert.equal(getMobileShellView(changing).active, null);
  assert.equal(update(changing, first.complete), changing);

  const second = startNotice(resolveAccess(changing));
  assert.equal(update(second.checking, first.complete), second.checking);
  const returning = resolveAccess(changeSession(second.checking, "a"));
  const staleOpen = {
    type: "open-notice",
    inbox: first.inbox,
    noticeId,
  } as const;
  assert.equal(update(returning, staleOpen), returning);
  const current = startNotice(returning);
  assert.notEqual(current.inbox.scope, first.inbox.scope);
  assert.equal(update(current.checking, first.complete), current.checking);
  assert.equal(update(current.checking, second.complete), current.checking);
  assert.equal(
    getNoticeNavigationView(current.checking.notices).status,
    "checking",
  );
  assert.deepEqual(
    getNoticeNavigationView(update(current.checking, current.complete).notices),
    {
      status: "open",
      screen: "S12",
      label: "Hợp đồng",
      destination: { contractId, workspace: "landlord" },
      canGoBack: true,
    },
  );
});

for (const status of [403, 404] as const) {
  test(`NOTIF-03 after a new session receives ${status}, only its notice summary remains`, () => {
    const previous = startNotice(
      resolveAccess(changeSession(createMobileShell(), "a")),
    );
    const opened = update(previous.checking, previous.complete);
    const pending = changeSession(opened, "a");
    assert.equal(getNoticeNavigationView(pending.notices).status, "sign-in");
    assert.equal(
      "destination" in getNoticeNavigationView(pending.notices),
      false,
    );

    const current = startNotice(resolveAccess(pending));
    const denied = {
      ...current.complete,
      result: { ...current.complete.result, status },
    };
    const blocked = update(current.checking, denied);
    assert.deepEqual(getNoticeNavigationView(blocked.notices), {
      status: "blocked",
      screen: "S17",
      label: "Không thể mở mục này",
      notice: summary,
      workspace: "landlord",
      workspaceLabel: "Chủ trọ",
      canGoBack: true,
      canRetry: false,
    });
    assert.equal(getPendingNoticeCheck(blocked.notices), null);
    assert.equal(update(blocked, previous.complete), blocked);
  });
}

test("Q15 switching to the tenant workspace requires its own contract relationship", () => {
  const landlord = startNotice(
    resolveAccess(changeSession(createMobileShell(), "a")),
  );
  const tenant = update(landlord.checking, {
    type: "switch-mode",
    mode: "tenant",
  });
  const current = startNotice(tenant);
  assert.equal(current.inbox.scope.workspace, "tenant");
  assert.equal(update(current.checking, landlord.complete), current.checking);
  const wrongRelationship = update(current.checking, {
    ...current.complete,
    result: { ...current.complete.result, relationship: "landlord" },
  });
  assert.equal(
    getNoticeNavigationView(wrongRelationship.notices).status,
    "unavailable",
  );
  const opened = update(current.checking, current.complete);
  const view = getNoticeNavigationView(opened.notices);
  assert.equal(view.status, "open");
  assert.equal(view.destination.workspace, "tenant");
  const back = update(opened, { type: "enter-notice-inbox" });
  assert.equal(getNoticeNavigationView(back.notices).status, "inbox");
  assert.equal(update(back, current.complete), back);
});

test("session refresh invalidates the notice until the workspace resolves again", () => {
  const old = startNotice(
    resolveAccess(changeSession(createMobileShell(), "a")),
  );
  const opened = update(old.checking, old.complete);
  const foreground = update(opened, { type: "recheck-notice" });
  const view = getNoticeNavigationView(foreground.notices);
  assert.equal(view.status, "checking");
  assert.equal("destination" in view, false);
  assert.equal(update(foreground, old.complete), foreground);

  const refreshing = update(foreground, { type: "refresh-access" });
  assert.equal(refreshing.notices.scope, null);
  const unresolved = resolveAccess(refreshing, { capabilities: ["LANDLORD"] });
  assert.equal(unresolved.notices.scope, null);
  assert.equal(getMobileShellView(unresolved).notice?.status, "pending");
  const restored = resolveAccess(
    update(unresolved, { type: "refresh-access" }),
  );
  const current = startNotice(restored);
  assert.notEqual(current.inbox.scope, old.inbox.scope);
  assert.equal(update(current.checking, old.complete), current.checking);
  assert.equal(
    getNoticeNavigationView(update(current.checking, current.complete).notices)
      .status,
    "open",
  );
});

test("a current 401 resets protected shell state and a stale 401 cannot sign out the next session", () => {
  const old = startNotice(
    resolveAccess(changeSession(createMobileShell(), "a")),
  );
  const expired = {
    ...old.complete,
    result: { ...old.complete.result, status: 401 },
  } as const;
  const guest = update(old.checking, expired);
  assert.equal(guest.access.status, "guest");
  assert.deepEqual(guest.history, ["find"]);
  assert.equal(guest.navigationEpoch, old.checking.navigationEpoch + 1);
  assert.equal(getNoticeNavigationView(guest.notices).status, "sign-in");
  assert.equal(update(guest, old.complete), guest);

  const restored = startNotice(resolveAccess(changeSession(guest, "a")));
  assert.equal(update(restored.checking, expired), restored.checking);
  assert.equal(
    getNoticeNavigationView(
      update(restored.checking, restored.complete).notices,
    ).status,
    "open",
  );
});

test("AUTH-04/Q15 returning to the same workspace discards its earlier foreground lookup", () => {
  const first = startNotice(
    resolveAccess(changeSession(createMobileShell(), "a")),
  );
  const foreground = recheckOpenNotice(first);
  const tenant = update(foreground.checking, {
    type: "switch-mode",
    mode: "tenant",
  });
  assert.equal(getNoticeNavigationView(tenant.notices).status, "inbox");
  assertIgnoresLateRead(tenant, foreground.complete);

  const tenantForeground = recheckOpenNotice(startNotice(tenant));
  const returning = update(tenantForeground.checking, {
    type: "switch-mode",
    mode: "landlord",
  });
  assert.equal(getNoticeNavigationView(returning.notices).status, "inbox");
  assert.equal(
    update(returning, { type: "open-notice", inbox: first.inbox, noticeId }),
    returning,
  );

  const current = startNotice(returning);
  assert.equal(current.inbox.scope.workspace, "landlord");
  assertIgnoresLateRead(current.checking, foreground.complete);
  assertIgnoresLateRead(current.checking, tenantForeground.complete);
  assert.equal(
    getNoticeNavigationView(update(current.checking, current.complete).notices)
      .status,
    "open",
  );
});

test("NOTIF-03 signing out during a foreground lookup hides notice data across same-account sign-in", () => {
  const first = startNotice(
    resolveAccess(changeSession(createMobileShell(), "a")),
  );
  const foreground = recheckOpenNotice(first);
  const guest = changeSession(foreground.checking, null);
  assert.equal(guest.access.status, "guest");
  assert.deepEqual(getNoticeNavigationView(guest.notices), {
    status: "sign-in",
    label: "Đăng nhập lại để xem thông báo",
    canGoBack: false,
  });
  assertIgnoresLateRead(guest, foreground.complete);

  const signingIn = changeSession(guest, "a");
  assert.equal(signingIn.notices.scope, null);
  assertIgnoresLateRead(signingIn, foreground.complete);
  const signedIn = resolveAccess(signingIn);
  assert.equal(getNoticeNavigationView(signedIn.notices).status, "inbox");
  assert.equal(
    update(signedIn, { type: "open-notice", inbox: first.inbox, noticeId }),
    signedIn,
  );
  const current = startNotice(signedIn);
  assertIgnoresLateRead(current.checking, foreground.complete);
  assert.equal(
    getNoticeNavigationView(update(current.checking, current.complete).notices)
      .status,
    "open",
  );
});

test("NOTIF-03 a newer foreground lookup takes precedence over a late 200 or 401 in the same scope", () => {
  const first = startNotice(
    resolveAccess(changeSession(createMobileShell(), "a")),
  );
  const foreground = recheckOpenNotice(first);
  const resumedAgain = update(foreground.checking, { type: "recheck-notice" });
  const check = getPendingNoticeCheck(resumedAgain.notices);
  assert.ok(check);
  assert.equal(check.scope, foreground.complete.check.scope);
  assertIgnoresLateRead(resumedAgain, foreground.complete);
  assert.equal(
    "destination" in getNoticeNavigationView(resumedAgain.notices),
    false,
  );
  const blocked = update(resumedAgain, {
    ...foreground.complete,
    check,
    result: { ...foreground.complete.result, status: 403 },
  });
  assert.deepEqual(getNoticeNavigationView(blocked.notices), {
    status: "blocked",
    screen: "S17",
    label: "Không thể mở mục này",
    notice: summary,
    workspace: "landlord",
    workspaceLabel: "Chủ trọ",
    canGoBack: true,
    canRetry: false,
  });
  assertIgnoresLateRead(blocked, foreground.complete);
});

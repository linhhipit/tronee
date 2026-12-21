import assert from "node:assert/strict";
import test from "node:test";

import {
  createMobileShell,
  updateMobileShell as update,
  type MobileShellState,
} from "../../src/shell/navigation.ts";
import {
  getNoticeCenterView,
  getNoticeNavigationView,
  getPendingNoticeCheck,
  type NoticeInbox,
} from "../../src/shell/noticeNavigation.ts";
import { createWorkspaceMemory } from "../../src/shell/workspaceMemory.ts";

const contractId = "00000000-0000-4000-8000-000000000002";
const approvedSummary = {
  title: "Cập nhật hợp đồng",
  body: "Có thay đổi về hồ sơ thuê của bạn.",
};
const firstReadAt = "2026-12-20T10:00:00Z";
const projection = {
  capabilities: ["LANDLORD"],
  permissions: { tenant: ["contract.read"], landlord: ["contract.read"] },
};
const storage = {
  read: async () => "tenant",
  write: async () => assert.fail("temporary navigation wrote a preference"),
};

async function signIn(
  memory = createWorkspaceMemory(storage, "device"),
  accountId = "a",
  access = projection,
) {
  const state = update(createMobileShell(), {
    type: "session-changed",
    accountId,
  });
  assert.equal(state.access.status, "checking");
  return update(
    state,
    await memory.restoreAccess(state.access.request, access),
  );
}

function inboxFor(state: MobileShellState): NoticeInbox {
  assert.ok(state.notices.scope);
  return {
    scope: state.notices.scope,
    items: [
      {
        id: "a1",
        workspace: "tenant",
        context: "contract",
        readAt: firstReadAt,
        target: { type: "contract", id: contractId },
        summary: approvedSummary,
      },
      {
        id: "a2",
        workspace: "landlord",
        context: "contract",
        readAt: null,
        target: {
          type: "contract",
          id: contractId,
          url: "https://other.invalid/private",
          cachedDocument: "PRIVATE_CONTRACT_CONTENT",
        },
        summary: approvedSummary,
      },
      { id: "a3", workspace: "tenant", context: "rental", read: false },
    ],
  };
}

test("D57-147 filters by workspace, derives unread badges and shows the approved summary with context", async () => {
  const active = await signIn();
  const inbox = inboxFor(active);
  const all = getNoticeCenterView(active.notices, inbox, "all");
  assert.deepEqual(all.filters, [
    { id: "all", label: "Tất cả", unread: 2 },
    { id: "tenant", label: "Người thuê", unread: 1 },
    { id: "landlord", label: "Chủ trọ", unread: 1 },
  ]);
  assert.deepEqual(
    all.items.map(({ id, workspace, contextLabel }) => [
      id,
      workspace,
      contextLabel,
    ]),
    [
      ["a1", "tenant", "Hợp đồng"],
      ["a2", "landlord", "Hợp đồng"],
      ["a3", "tenant", "Yêu cầu thuê"],
    ],
  );
  const owner = getNoticeCenterView(active.notices, inbox, "landlord");
  assert.deepEqual(
    owner.items.map(({ id }) => id),
    ["a2"],
  );
  assert.deepEqual(owner.items[0]?.summary, approvedSummary);
  assert.doesNotMatch(JSON.stringify(owner), /PRIVATE|other.invalid|00000000/);
  const guest = update(active, { type: "session-changed", accountId: null });
  const different = await signIn(undefined, "b");
  for (const state of [guest, different]) {
    assert.deepEqual(
      getNoticeCenterView(state.notices, inbox, "all").items,
      [],
    );
    assert.equal(
      getNoticeCenterView(state.notices, inbox, "all").filters[0]?.unread,
      0,
    );
  }

  const revoked = await signIn(undefined, "a", {
    ...projection,
    capabilities: ["TENANT"],
  });
  const currentInbox = { ...inbox, scope: inboxFor(revoked).scope };
  assert.deepEqual(
    getNoticeCenterView(revoked.notices, currentInbox, "all").items.map(
      ({ id }) => id,
    ),
    ["a1", "a2", "a3"],
  );
  const blocked = update(revoked, {
    type: "open-notice",
    inbox: currentInbox,
    noticeId: "a2",
  });
  assert.equal(getPendingNoticeCheck(blocked.notices), null);
  const view = getNoticeNavigationView(blocked.notices);
  assert.equal(view.status, "blocked");
  assert.deepEqual(view.notice, approvedSummary);
  assert.equal(view.workspace, "landlord");
  assert.equal(view.workspaceLabel, "Chủ trọ");
  assert.equal(view.contextLabel, "Hợp đồng");
  assert.equal("destination" in view, false);
  assert.deepEqual(blocked.notices.pendingReads, []);
  assert.doesNotMatch(JSON.stringify(view), /PRIVATE|other.invalid|00000000/);

  const disallowedTargetInbox: NoticeInbox = {
    scope: currentInbox.scope,
    items: [
      {
        id: "a-ext",
        workspace: "tenant",
        context: "contract",
        readAt: null,
        target: {
          type: "contract",
          id: "https://other.invalid/redirect",
          url: "https://other.invalid/redirect",
        },
        summary: approvedSummary,
      },
    ],
  };
  const disallowedCenter = getNoticeCenterView(
    revoked.notices,
    disallowedTargetInbox,
  );
  assert.deepEqual(disallowedCenter.items[0]?.summary, approvedSummary);
  assert.doesNotMatch(JSON.stringify(disallowedCenter), /other\.invalid/);
  const disallowedOpen = update(revoked, {
    type: "open-notice",
    inbox: disallowedTargetInbox,
    noticeId: "a-ext",
  });
  assert.equal(getPendingNoticeCheck(disallowedOpen.notices), null);
  const disallowedView = getNoticeNavigationView(disallowedOpen.notices);
  assert.equal(disallowedView.status, "blocked");
  assert.deepEqual(disallowedView.notice, approvedSummary);
  assert.equal(disallowedView.workspace, "tenant");
  assert.equal(disallowedView.workspaceLabel, "Người thuê");
  assert.equal(disallowedView.contextLabel, "Hợp đồng");
  assert.deepEqual(disallowedOpen.notices.pendingReads, []);
  assert.doesNotMatch(JSON.stringify(disallowedView), /other\.invalid/);
});

test("D57-147 a correct cross-workspace 200 opens temporarily and read waits for screen confirmation", async () => {
  const memory = createWorkspaceMemory(storage, "device");
  const active = await signIn(memory);
  const inbox = inboxFor(active);
  const selected = update(active, {
    type: "open-notice",
    inbox,
    noticeId: "a2",
  });
  const check = getPendingNoticeCheck(selected.notices);
  assert.ok(check);
  assert.equal(check.workspace, "landlord");
  assert.equal(selected.mode, "tenant");
  const complete = {
    type: "notice-resolved",
    inbox,
    check,
    result: {
      status: 200,
      scope: inbox.scope,
      contractId,
      relationship: "landlord",
    },
  } as const;
  const wrong = update(selected, {
    ...complete,
    result: { ...complete.result, relationship: "tenant" },
  });
  assert.equal(wrong.mode, "tenant");
  assert.equal(getNoticeNavigationView(wrong.notices).status, "unavailable");
  const opened = memory.apply(selected, complete);
  assert.equal(opened.saved, null);
  assert.equal(opened.state.mode, "landlord");
  assert.equal(opened.state.navigationEpoch, selected.navigationEpoch + 1);
  const view = getNoticeNavigationView(opened.state.notices);
  assert.equal(view.status, "open");
  assert.deepEqual(view.destination, { contractId, workspace: "landlord" });
  assert.deepEqual(opened.state.notices.pendingReads, []);
  const confirm = { type: "notice-destination-opened", check } as const;
  const acknowledged = update(opened.state, confirm);
  const [mark] = acknowledged.notices.pendingReads;
  assert.ok(mark);
  assert.equal(mark.noticeId, "a2");
  assert.equal(mark.scope, inbox.scope);
  assert.equal(update(acknowledged, confirm), acknowledged);
  const saved = update(acknowledged, {
    type: "notice-read-saved",
    request: mark,
  });
  assert.deepEqual(saved.notices.pendingReads, []);
  assert.equal(
    getNoticeCenterView(saved.notices, inbox, "landlord").filters[2]?.unread,
    0,
  );
  const exited = update(saved, { type: "enter-notice-inbox" });
  assert.equal(getNoticeNavigationView(exited.notices).status, "inbox");
  assert.equal(update(exited, confirm), exited);
  assert.equal((await signIn(memory)).mode, "tenant");
});

for (const [noticeId, readAt] of [
  ["a1", firstReadAt],
  ["a2", null],
] as const) {
  test(`NOTIF-03b keeps approved content and ReadAt ${readAt ?? "null"} after denied or unavailable opens`, async () => {
    const active = await signIn();
    const inbox = inboxFor(active);
    const notice = inbox.items.find(({ id }) => id === noticeId);
    assert.ok(notice);
    assert.equal(notice.readAt, readAt);
    Object.freeze(notice);
    const initial = getNoticeCenterView(active.notices, inbox);
    assert.equal(
      initial.items.find(({ id }) => id === noticeId)?.unread,
      readAt === null,
    );
    const selected = update(active, { type: "open-notice", inbox, noticeId });
    const check = getPendingNoticeCheck(selected.notices);
    assert.ok(check);
    for (const [status, expected] of [
      ["expired", "expired"],
      ["deleted", "deleted"],
      [403, "blocked"],
      [404, "blocked"],
      ["unavailable", "unavailable"],
      ["offline", "offline"],
    ] as const) {
      const result = {
        status,
        scope: inbox.scope,
        contractId,
        cachedRecord: {
          body: "PRIVATE_CONTRACT_CONTENT",
          url: "https://other.invalid/private",
        },
      };
      const failed = update(selected, {
        type: "notice-resolved",
        inbox,
        check,
        result,
      });
      const view = getNoticeNavigationView(failed.notices);
      assert.equal(failed.mode, "tenant");
      assert.equal(view.status, expected);
      assert.equal(view.canGoBack, true);
      assert.deepEqual(view.notice, approvedSummary);
      assert.equal(view.workspace, notice.workspace);
      assert.equal(
        view.workspaceLabel,
        notice.workspace === "landlord" ? "Chủ trọ" : "Người thuê",
      );
      assert.equal(view.contextLabel, "Hợp đồng");
      assert.equal("destination" in view, false);
      assert.doesNotMatch(
        JSON.stringify(view),
        /PRIVATE|other.invalid|00000000/,
      );
      assert.equal(
        update(failed, { type: "notice-destination-opened", check }),
        failed,
      );
      assert.deepEqual(failed.notices.pendingReads, []);
      const returned = update(failed, { type: "back" });
      assert.deepEqual(getNoticeCenterView(returned.notices, inbox), initial);
      assert.equal(notice.readAt, readAt);
    }
    if (readAt !== null) {
      const opened = update(selected, {
        type: "notice-resolved",
        inbox,
        check,
        result: {
          status: 200,
          scope: inbox.scope,
          contractId,
          relationship: "tenant",
        },
      });
      assert.equal(getNoticeNavigationView(opened.notices).status, "open");
      const confirmed = update(opened, {
        type: "notice-destination-opened",
        check,
      });
      assert.deepEqual(confirmed.notices.pendingReads, []);
      assert.equal(notice.readAt, readAt);
    }
  });
}

test("D57-147 a live approval adds the newly authorized workspace without interrupting the selected notice", async () => {
  const active = await signIn(undefined, "a", {
    ...projection,
    capabilities: ["TENANT"],
  });
  assert.equal(active.access.status, "ready");
  const inbox = inboxFor(active);
  const opening = update(active, {
    type: "open-notice",
    inbox,
    noticeId: "a1",
  });
  const approved = update(opening, {
    type: "landlord-approval-received",
    request: active.access.request,
    projection,
  });
  assert.equal(approved.notices.selection, opening.notices.selection);
  assert.equal(approved.mode, "tenant");
  const approvalInbox: NoticeInbox = {
    ...inbox,
    items: [
      ...inbox.items,
      {
        id: "approval",
        workspace: "tenant",
        context: "landlord-approved",
        read: false,
      },
    ],
  };
  const center = getNoticeCenterView(approved.notices, approvalInbox, "all");
  assert.deepEqual(
    center.items.map(({ id }) => id),
    ["a1", "a2", "a3", "approval"],
  );
  assert.deepEqual(center.items.at(-1)?.workspaceSwitch, {
    label: "Chuyển sang Chủ trọ",
    action: { type: "switch-mode", mode: "landlord" },
  });
});

test("D57-147 a current read can recover from a write failure and stale acknowledgments cannot affect another session", async () => {
  const active = await signIn();
  const inbox = inboxFor(active);
  const selected = update(active, {
    type: "open-notice",
    inbox,
    noticeId: "a2",
  });
  const check = getPendingNoticeCheck(selected.notices);
  assert.ok(check);
  const open = update(selected, {
    type: "notice-resolved",
    inbox,
    check,
    result: {
      status: 200,
      scope: inbox.scope,
      contractId,
      relationship: "landlord",
    },
  });
  const confirm = { type: "notice-destination-opened", check } as const;
  const acknowledged = update(open, confirm);
  const [first] = acknowledged.notices.pendingReads;
  assert.ok(first);
  const failed = update(acknowledged, {
    type: "notice-read-failed",
    request: first,
  });
  assert.equal(
    getNoticeCenterView(failed.notices, inbox, "all").filters[0]?.unread,
    2,
  );
  const retry = update(failed, confirm);
  const [second] = retry.notices.pendingReads;
  assert.ok(second);
  assert.notEqual(second, first);
  const back = update(retry, { type: "back" });
  assert.equal(getNoticeNavigationView(back.notices).status, "inbox");
  assert.equal(
    update(back, { type: "notice-read-saved", request: first }),
    back,
  );
  const guest = update(back, { type: "session-changed", accountId: null });
  assert.equal(
    update(guest, { type: "notice-read-saved", request: second }),
    guest,
  );
});

for (const activeMode of ["tenant", "landlord"] as const) {
  test(`D57-147 NOTIF-03b keeps unclassified notices out of ${activeMode} counts and blocks opening without changing ReadAt`, async () => {
    const modeStorage = {
      read: async () => activeMode,
      write: async () => assert.fail("unclassified notice wrote a preference"),
    };
    const active = await signIn(createWorkspaceMemory(modeStorage, "device"));
    assert.equal(active.mode, activeMode);
    assert.ok(active.notices.scope);
    const unclassifiedUnread = Object.freeze({
      id: "u-null",
      workspace: null,
      context: "contract" as const,
      readAt: null,
      target: {
        type: "contract",
        id: contractId,
        url: "https://other.invalid/private",
        cachedDocument: "PRIVATE_CONTRACT_CONTENT",
      },
      summary: approvedSummary,
    });
    const unclassifiedRead = Object.freeze({
      id: "u-read",
      context: "contract" as const,
      readAt: firstReadAt,
      target: {
        type: "contract",
        id: contractId,
        url: "https://other.invalid/private",
        cachedDocument: "PRIVATE_CONTRACT_CONTENT",
      },
      summary: approvedSummary,
    });
    const inbox: NoticeInbox = {
      scope: active.notices.scope,
      items: [
        {
          id: "t-unread",
          workspace: "tenant",
          context: "rental",
          readAt: null,
          summary: approvedSummary,
        },
        {
          id: "l-unread",
          workspace: "landlord",
          context: "contract",
          readAt: null,
          target: { type: "contract", id: contractId },
          summary: approvedSummary,
        },
        unclassifiedUnread,
        unclassifiedRead,
      ],
    };

    const all = getNoticeCenterView(active.notices, inbox, "all");
    assert.deepEqual(all.filters, [
      { id: "all", label: "Tất cả", unread: 3 },
      { id: "tenant", label: "Người thuê", unread: 1 },
      { id: "landlord", label: "Chủ trọ", unread: 1 },
    ]);
    assert.deepEqual(
      getNoticeCenterView(active.notices, inbox, "tenant").items.map(
        ({ id }) => id,
      ),
      ["t-unread"],
    );
    assert.deepEqual(
      getNoticeCenterView(active.notices, inbox, "landlord").items.map(
        ({ id }) => id,
      ),
      ["l-unread"],
    );
    assert.doesNotMatch(JSON.stringify(all), /PRIVATE|other\.invalid|00000000/);

    for (const [notice, expectedReadAt] of [
      [unclassifiedUnread, null],
      [unclassifiedRead, firstReadAt],
    ] as const) {
      const row = all.items.find(({ id }) => id === notice.id);
      assert.ok(row);
      assert.equal(row.workspace, null);
      assert.equal(row.workspaceLabel, null);
      assert.equal(row.contextLabel, "Hợp đồng");
      assert.deepEqual(row.summary, approvedSummary);
      assert.equal(row.unread, expectedReadAt === null);
      assert.equal(row.workspaceSwitch, null);

      const blocked = update(active, {
        type: "open-notice",
        inbox,
        noticeId: notice.id,
      });
      assert.equal(getPendingNoticeCheck(blocked.notices), null);
      assert.equal(blocked.mode, activeMode);
      assert.equal(blocked.navigationEpoch, active.navigationEpoch);
      assert.deepEqual(blocked.notices.pendingReads, []);
      assert.equal(update(blocked, { type: "recheck-notice" }), blocked);

      const view = getNoticeNavigationView(blocked.notices);
      assert.equal(view.status, "blocked");
      assert.equal(view.screen, "S17");
      assert.equal(view.canGoBack, true);
      assert.equal(view.canRetry, false);
      assert.deepEqual(view.notice, approvedSummary);
      assert.equal("workspace" in view, false);
      assert.equal("workspaceLabel" in view, false);
      assert.equal(
        "contextLabel" in view ? view.contextLabel : null,
        "Hợp đồng",
      );
      assert.equal("destination" in view, false);
      assert.doesNotMatch(
        JSON.stringify(view),
        /PRIVATE|other\.invalid|00000000/,
      );

      const returned = update(blocked, { type: "back" });
      assert.deepEqual(
        getNoticeCenterView(returned.notices, inbox, "all"),
        all,
      );
      assert.equal(notice.readAt, expectedReadAt);
    }
  });
}

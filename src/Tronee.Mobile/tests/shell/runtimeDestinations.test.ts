import assert from "node:assert/strict";
import test from "node:test";

import {
  createIdentityApi,
  IdentityError,
} from "../../src/features/auth/api/identityApi.ts";
import { createAccountSession } from "../../src/features/auth/session/accountSession.ts";
import {
  createNoticeNavigation,
  getNoticeCenterView,
} from "../../src/shell/noticeNavigation.ts";
import {
  createInboxReader,
  unavailableContractDestination,
} from "../../src/shell/runtimeDestinations.ts";
import { readRuntimeLink } from "../../src/shell/runtimeLinkCheck.ts";

const accountId = "00000000-0000-4000-8000-000000000001";
const contractId = "00000000-0000-4000-8000-000000000002";
const scope = { accountId, workspace: "tenant", sessionEpoch: 2 } as const;

test("NOTIF-03 inbox preserves approved summaries and counts without exposing hints", async () => {
  const calls: string[] = [];
  const inbox = createInboxReader({
    async authorized(id, path) {
      assert.equal(id, 2);
      calls.push(path);
      return {
        items: [
          {
            id: contractId,
            workspace: "landlord",
            context: "contract",
            title: "Bạn có thông báo hợp đồng",
            body: "Kiểm tra thông báo trong ứng dụng.",
            readAt: null,
            hint: { type: "contract", id: contractId },
          },
        ],
        unread: { all: 5, tenant: 2, landlord: 3 },
        nextCursor: "opaque+next",
      };
    },
  });
  const result = await inbox.page(
    2,
    scope,
    "landlord",
    new AbortController().signal,
    "cursor+next",
  );
  assert.deepEqual(calls, [
    "/api/notifications?workspace=landlord&limit=20&cursor=cursor%2Bnext",
  ]);
  assert.equal(result.inbox.scope, scope);
  assert.equal(result.inbox.items[0]?.target, undefined);
  assert.equal(result.inbox.items[0]?.readAt, null);
  assert.deepEqual(result.unread, { all: 5, tenant: 2, landlord: 3 });
});

test("NOTIF-07 checks the active recipient before opening a link to notifications", async () => {
  let reads = 0;
  const inbox = {
    async page() {
      reads++;
      return {
        inbox: { scope, items: [] },
        unread: { all: 0, tenant: 0, landlord: 0 },
        nextCursor: null,
      };
    },
  };
  const contracts = {
    async read() {
      throw new Error("unexpected contract read");
    },
  };
  const signal = new AbortController().signal;
  const allowed = await readRuntimeLink(
    { accountId, screen: "notifications" },
    scope,
    2,
    inbox,
    contracts,
    signal,
  );
  const denied = await readRuntimeLink(
    { accountId: "other", screen: "notifications" },
    scope,
    2,
    inbox,
    contracts,
    signal,
  );
  assert.equal(allowed.result.status, 200);
  assert.equal(denied.result.status, 403);
  assert.equal(reads, 1);
});

test("AUTH-04 offers the workspace switch only for landlord-approved kind", async () => {
  const navigation = createNoticeNavigation(scope, ["tenant", "landlord"]);
  assert.ok(navigation.scope);
  const inbox = createInboxReader({
    async authorized() {
      const entry = {
        id: contractId,
        workspace: "tenant",
        title: "Kết quả hồ sơ chủ trọ",
        body: "",
        readAt: null,
      };
      return {
        items: [
          {
            ...entry,
            kind: "landlord-approved",
            context: "landlord-registration",
          },
          {
            ...entry,
            id: accountId,
            kind: "landlord-rejected",
            context: "landlord-approved",
          },
          {
            ...entry,
            id: "00000000-0000-4000-8000-000000000003",
            workspace: null,
            context: "landlord-registration",
          },
        ],
        unread: { all: 3, tenant: 2, landlord: 0 },
        nextCursor: null,
      };
    },
  });
  const page = await inbox.page(
    2,
    navigation.scope,
    "all",
    new AbortController().signal,
  );
  const center = getNoticeCenterView(navigation, page.inbox);
  assert.deepEqual(
    center.items.map((item) => item.workspaceSwitch?.action.mode ?? null),
    ["landlord", null, null],
  );
  assert.equal(center.items[2]?.workspace, null);
});

test("NOTIF-07 a runtime contract link surfaces a denied read without record content", async () => {
  const inbox = {
    async page() {
      throw new Error("unexpected inbox read");
    },
  };
  const contracts = {
    async read(input: {
      sessionId: number;
      accountId: string;
      contractId: string;
    }) {
      assert.equal(input.sessionId, 2);
      assert.equal(input.accountId, accountId);
      assert.equal(input.contractId, contractId);
      throw new IdentityError(403);
    },
  };
  const denied = await readRuntimeLink(
    { accountId, contractId },
    scope,
    2,
    inbox,
    contracts,
    new AbortController().signal,
  );
  assert.equal(denied.result.status, 403);
  assert.equal(denied.title, undefined);
});

test("PR #50 lists billing and payment labels through the Identity bearer transport", async () => {
  const origin = "https://api.example.invalid";
  const access = "fixture-access";
  const reader = createIdentityApi(origin, async (url, init) => {
    const headers = new Headers(init.headers);
    switch (url) {
      case origin + "/api/auth/login":
        return Response.json({
          accessToken: access,
          expiresAt: "2030-01-01T01:00:00Z",
        });
      case origin + "/api/auth/me":
        return Response.json({
          id: accountId,
          email: "mobile@example.invalid",
          displayName: "Tài khoản thử",
        });
      case origin + "/api/auth/workspaces":
        return Response.json({ allowedWorkspaces: ["tenant"] });
      case origin + "/api/notifications?workspace=all&limit=20":
        assert.equal(headers.get("Authorization"), "Bearer " + access);
        assert.equal(init.credentials, "omit");
        assert.equal(init.method, "GET");
        return Response.json({
          items: [
            {
              id: contractId,
              workspace: "tenant",
              kind: "invoice-issued",
              context: "billing",
              title: "Hóa đơn mới",
              body: "",
              createdAt: "2026-12-22T01:00:00Z",
              readAt: null,
            },
            {
              id: accountId,
              workspace: null,
              kind: "payment-result",
              context: "payment",
              title: "Kết quả thanh toán",
              body: "",
              createdAt: "2026-12-22T00:00:00Z",
              readAt: "2026-12-22T01:00:00Z",
            },
          ],
          unread: { all: 1, tenant: 1, landlord: 0 },
          nextCursor: null,
        });
      default:
        throw new Error("Unexpected API route");
    }
  });
  const session = createAccountSession(
    reader,
    async () => {},
    () => Date.parse("2026-12-22T01:00:00Z"),
  );
  await session.login("mobile@example.invalid", "Mật khẩu tổng hợp");
  const state = session.getSnapshot();
  assert.equal(state.status, "ready");
  const navigation = createNoticeNavigation(scope);
  assert.ok(navigation.scope);
  const page = await createInboxReader(session).page(
    state.id,
    navigation.scope,
    "all",
    new AbortController().signal,
  );
  const view = getNoticeCenterView(navigation, page.inbox);
  assert.deepEqual(
    view.items.map(({ contextLabel, unread }) => [contextLabel, unread]),
    [
      ["Hóa đơn", true],
      ["Thanh toán", false],
    ],
  );
  assert.deepEqual(page.unread, { all: 1, tenant: 1, landlord: 0 });
});

test("PR #50 contract links with no authorized record reader stay unavailable", async () => {
  const inbox = {
    async page() {
      throw new Error("unexpected inbox read");
    },
  };
  const read = await readRuntimeLink(
    { accountId, contractId },
    scope,
    2,
    inbox,
    unavailableContractDestination,
    new AbortController().signal,
  );
  assert.equal(read.result.status, "unavailable");
  assert.equal(read.title, undefined);
});

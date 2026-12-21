import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import test from "node:test";

import {
  IdentityError,
  createIdentityApi,
} from "../../../src/features/auth/api/identityApi.ts";
import { createAccountSession } from "../../../src/features/auth/session/accountSession.ts";

const accountA = "00000000-0000-4000-8000-000000000001";
const accountB = "00000000-0000-4000-8000-000000000002";

function fixture() {
  const firstAccess = randomUUID();
  let issuedAccess = firstAccess;
  let principal = accountA;
  let restore = false;
  let offline = false;
  let valid = true;
  let time = Date.parse("2026-12-21T01:00:00Z");
  let rotations = 0;
  let read: Promise<Response> | null = null;
  const events: string[] = [];
  const transport = createIdentityApi(
    "https://api.example.invalid",
    async (url, init) => {
      const path = new URL(url).pathname;
      events.push(path);
      const headers = new Headers(init.headers);
      if (path === "/api/auth/login" || path === "/api/auth/refresh") {
        if (!valid)
          return Response.json({ code: "session_invalid" }, { status: 401 });
        if (path === "/api/auth/refresh") {
          rotations++;
          issuedAccess = randomUUID();
        }
        return Response.json({
          accessToken: issuedAccess,
          expiresAt: new Date(time + 600_000).toISOString(),
        });
      }
      if (path === "/api/auth/logout") {
        assert.equal(restore, false);
        if (offline) throw new TypeError("Synthetic transport offline");
        return new Response(null, { status: 204 });
      }
      if (path === "/api/auth/me") {
        return Response.json({
          id: principal,
          email: "mobile@example.invalid",
          displayName: "Tài khoản thử",
        });
      }
      if (path === "/api/auth/workspaces") {
        return Response.json({ allowedWorkspaces: ["tenant", "admin"] });
      }
      if (path === "/api/notifications") {
        if (read) {
          const pending = read;
          read = null;
          return pending;
        }
        return headers.get("Authorization") === "Bearer " + firstAccess
          ? new Response(null, { status: 401 })
          : Response.json({ ok: true });
      }
      throw new Error("Unexpected route");
    },
  );
  const preference = {
    mayRestore: async () => restore,
    setMayRestore: async (value: boolean) => {
      restore = value;
    },
  };
  const create = () => createAccountSession(transport, preference, () => time);
  async function login(session: ReturnType<typeof create>) {
    await session.restore();
    await session.login("mobile@example.invalid", "mật khẩu tổng hợp");
    const snapshot = session.getSnapshot();
    assert.equal(snapshot.status, "ready");
    return snapshot;
  }
  return {
    create,
    login,
    events,
    advance: () => {
      time += 600_000;
    },
    expire: () => {
      valid = false;
    },
    makeOffline: () => {
      offline = true;
    },
    switchAccount: () => {
      principal = accountB;
    },
    futureResponse: (response: Promise<Response>) => {
      read = response;
    },
    rotations: () => rotations,
  };
}

test("T01 restricts workspaces to Identity, refreshes once for concurrent 401s and restores after restart", async () => {
  const testCase = fixture();
  const session = testCase.create();
  const ready = await testCase.login(session);
  assert.deepEqual(ready.account.workspaces, ["tenant"]);
  const values = await Promise.all([
    session.authorized(ready.id, "/api/notifications"),
    session.authorized(ready.id, "/api/notifications"),
  ]);
  assert.deepEqual(values, [{ ok: true }, { ok: true }]);
  assert.equal(testCase.rotations(), 1);
  const restarted = testCase.create();
  await restarted.restore();
  assert.equal(restarted.getSnapshot().status, "ready");
  assert.equal(testCase.rotations(), 2);
});

test("T01 expiry drops private session state and only attempts one rotation", async () => {
  const testCase = fixture();
  const session = testCase.create();
  const ready = await testCase.login(session);
  testCase.advance();
  testCase.expire();
  await assert.rejects(
    session.authorized(ready.id, "/api/notifications"),
    IdentityError,
  );
  assert.deepEqual(session.getSnapshot(), { status: "guest", expired: true });
  assert.equal(
    testCase.events.filter((path) => path.endsWith("/refresh")).length,
    1,
  );
});

test("D57-148 account switch discards an in-flight previous account read", async () => {
  const testCase = fixture();
  const session = testCase.create();
  const previous = await testCase.login(session);
  const response = Promise.withResolvers<Response>();
  testCase.futureResponse(response.promise);
  const oldRequest = session.authorized(previous.id, "/api/notifications");
  const rejected = assert.rejects(oldRequest, IdentityError);
  await session.logout();
  testCase.switchAccount();
  const current = await testCase.login(session);
  assert.notEqual(current.id, previous.id);
  assert.equal(current.account.profile.id, accountB);
  response.resolve(Response.json({ synthetic: true }));
  await rejected;
});

test("T01 offline logout closes local access and blocks cold-start cookie restore", async () => {
  const testCase = fixture();
  const session = testCase.create();
  await testCase.login(session);
  testCase.makeOffline();
  await assert.rejects(session.logout(), IdentityError);
  assert.equal(session.getSnapshot().status, "guest");
  const restarted = testCase.create();
  await restarted.restore();
  assert.equal(restarted.getSnapshot().status, "guest");
  assert.equal(testCase.rotations(), 0);
});

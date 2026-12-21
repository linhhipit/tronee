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
  let failedClearWrites = 0;
  let clearAttempts = 0;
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
        if (path === "/api/auth/login") valid = true;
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
        if (offline) throw new TypeError("Synthetic transport offline");
        valid = false;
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
  const clearLegacyRestoreFlag = async () => {
    clearAttempts++;
    if (failedClearWrites > 0) {
      failedClearWrites--;
      throw new Error("Synthetic storage unavailable");
    }
    restore = false;
  };
  const create = () =>
    createAccountSession(transport, clearLegacyRestoreFlag, () => time);
  async function login(session: ReturnType<typeof create>) {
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
    failClearWrites: (count: number) => {
      restore = true;
      failedClearWrites = count;
      clearAttempts = 0;
    },
    clearAttempts: () => clearAttempts,
    legacyRestoreAllowed: () => restore,
    cookieValid: () => valid,
    switchAccount: () => {
      principal = accountB;
    },
    futureResponse: (response: Promise<Response>) => {
      read = response;
    },
    rotations: () => rotations,
  };
}

test("T01 restricts workspaces to Identity and refreshes once for concurrent 401s", async () => {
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
});

test("T01 a fresh process requires explicit sign-in even with a valid cookie and legacy flag", async () => {
  const testCase = fixture();
  await testCase.login(testCase.create());
  testCase.failClearWrites(0);
  const restarted = testCase.create();
  await restarted.refresh();
  assert.equal(restarted.getSnapshot().status, "guest");
  assert.equal(testCase.rotations(), 0);
  await testCase.login(restarted);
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
  testCase.failClearWrites(0);
  testCase.makeOffline();
  await assert.rejects(session.logout(), IdentityError);
  assert.equal(session.getSnapshot().status, "guest");
  const restarted = testCase.create();
  await restarted.refresh();
  assert.equal(restarted.getSnapshot().status, "guest");
  assert.equal(testCase.rotations(), 0);
  assert.equal(testCase.clearAttempts(), 1);
  assert.equal(testCase.legacyRestoreAllowed(), false);
  assert.equal(testCase.cookieValid(), true);
});

test("PR #48 retries clearing the restore flag when the first write and revocation fail", async () => {
  const testCase = fixture();
  const session = testCase.create();
  await testCase.login(session);
  testCase.failClearWrites(1);
  testCase.makeOffline();

  await assert.rejects(session.logout(), IdentityError);
  const restarted = testCase.create();
  await restarted.refresh();
  assert.equal(restarted.getSnapshot().status, "guest");
  assert.equal(testCase.clearAttempts(), 2);
  assert.equal(testCase.legacyRestoreAllowed(), false);
  assert.equal(testCase.rotations(), 0);
});

test("PR #48 new process stays a guest when storage and revocation both fail permanently", async () => {
  const testCase = fixture();
  const session = testCase.create();
  await testCase.login(session);
  testCase.failClearWrites(Infinity);
  testCase.makeOffline();

  await assert.rejects(session.logout(), IdentityError);
  assert.equal(session.getSnapshot().status, "guest");
  assert.equal(testCase.legacyRestoreAllowed(), true);
  assert.equal(testCase.cookieValid(), true);

  const restarted = testCase.create();
  await restarted.refresh();
  assert.equal(restarted.getSnapshot().status, "guest");
  assert.equal(testCase.clearAttempts(), 2);
  assert.equal(testCase.rotations(), 0);
});

test("PR #48 server revocation succeeds despite repeated flag write errors", async () => {
  const testCase = fixture();
  const session = testCase.create();
  await testCase.login(session);
  testCase.failClearWrites(Infinity);

  await session.logout();
  const restarted = testCase.create();
  await restarted.refresh();
  assert.equal(restarted.getSnapshot().status, "guest");
  assert.equal(testCase.clearAttempts(), 2);
  assert.equal(testCase.cookieValid(), false);
  assert.equal(
    testCase.events.filter((path) => path.endsWith("/refresh")).length,
    0,
  );
});

test("PR #48 a guest can sign in explicitly after logout and restart", async () => {
  const testCase = fixture();
  const session = testCase.create();
  await testCase.login(session);
  await session.logout();

  testCase.switchAccount();
  const next = await testCase.login(testCase.create());
  assert.equal(next.account.profile.id, accountB);
  assert.equal(testCase.rotations(), 0);
});

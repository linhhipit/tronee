import assert from "node:assert/strict";
import test from "node:test";

import {
  createDeepLinkIntentStore,
  type DeepLinkIntent,
} from "../../src/shell/deepLink.ts";
import {
  createMobileShell,
  updateMobileShell as update,
} from "../../src/shell/navigation.ts";

const contractId = "00000000-0000-4000-8000-000000000002";
const path = `/contracts/${contractId}`;
const webOrigin = "https://app.example.invalid";
const ttl = 30 * 60 * 1000;

function shell(accountId: string, capabilities = ["LANDLORD"]) {
  const pending = update(createMobileShell(), {
    type: "session-changed",
    accountId,
  });
  assert.equal(pending.access.status, "checking");
  return update(pending, {
    type: "access-resolved",
    request: pending.access.request,
    projection: {
      capabilities,
      permissions: { tenant: ["contract.read"], landlord: ["contract.read"] },
    },
  });
}

function setup(start = 1000) {
  let time = start;
  let persisted: DeepLinkIntent | null = null;
  const storage = {
    read: async () => persisted,
    write: async (intent: DeepLinkIntent | null) => {
      persisted = intent;
    },
  };
  const now = () => time;
  const makeStore = () =>
    createDeepLinkIntentStore({ now, storage, webOrigin });
  return {
    store: makeStore(),
    makeStore,
    storage,
    advance: (ms: number) => {
      time += ms;
    },
  };
}

test("D57-148 allows only known contract routes and fixed application origins", () => {
  const { store } = setup();
  const variants = [path, `${webOrigin}${path}`, `tronee-dev:/${path}`];
  for (const url of variants) assert.equal(store.capture(url).accepted, true);
  for (const url of [
    `https://other.invalid${path}`,
    `${webOrigin}.other.invalid${path}`,
    `${webOrigin}@other.invalid${path}`,
    `//other.invalid${path}`,
    `javascript:${path}`,
    `other:/${path}`,
    `${path}?next=/sign`,
    `${path}#sign`,
    `${path}/sign`,
    `/contract-signing/${contractId}`,
    `${path}/../${contractId}`,
    path.replace("/contracts", "/%63ontracts"),
    "\\" + path,
    path + "\n",
  ])
    assert.equal(store.capture(url).accepted, false, url);
});

test("D57-148 maps the two Web HTTPS routes only on the exact configured origin", () => {
  const { store } = setup();
  const contract = `/hop-dong/${contractId}`;
  for (const value of [contract, "/thong-bao"]) {
    assert.equal(store.capture(webOrigin + value).accepted, true);
    for (const input of [
      value,
      `tronee-dev:/${value}`,
      `https://other.invalid${value}`,
      `${webOrigin}.other.invalid${value}`,
      `${webOrigin}:443${value}`,
      `${webOrigin}/extra/..${value}`,
      `${webOrigin}${value}?next=/sign`,
      `${webOrigin}${value}#sign`,
      `${webOrigin}${value}/`,
    ]) {
      assert.equal(store.capture(input).accepted, false, input);
    }
  }
  assert.equal(
    store.capture(`${webOrigin}/hop-dong/not-an-id`).accepted,
    false,
  );
});

test("D57-148 resumes the public contract link only after a fresh record check", async () => {
  const { store, makeStore } = setup();
  const captured = store.capture(`${webOrigin}/hop-dong/${contractId}`, "a");
  assert.equal(captured.accepted, true);
  const duplicate = store.capture(path, "a");
  assert.equal(duplicate.saved, null);
  await captured.saved;
  assert.equal(store.resume(createMobileShell()).status, "sign-in");
  const restored = makeStore();
  await restored.restore();
  assert.equal(restored.resume(shell("b")).status, "wrong-account");
  const signedIn = shell("a");
  const checking = restored.resume(signedIn);
  assert.equal(checking.status, "checking");
  const read = {
    status: 200,
    contractId,
    accountId: "a",
    relationship: "landlord",
  } as const;
  assert.equal(
    restored.complete(shell("a"), checking.check, read).view.status,
    "ignored",
  );
  assert.equal(
    restored.complete(signedIn, checking.check, read).view.status,
    "open",
  );
});

test("D57-147 restores notifications only for the active recipient and a fresh inbox scope", async () => {
  const { store, makeStore, storage } = setup();
  await store.capture(`${webOrigin}/thong-bao`, "a").saved;
  assert.equal(store.resume(createMobileShell()).status, "sign-in");
  const restored = makeStore();
  await restored.restore();
  const a = shell("a");
  const b = shell("b");
  assert.ok(a.notices.scope);
  assert.ok(b.notices.scope);
  assert.equal(restored.resume(b).status, "wrong-account");
  const checking = restored.resume(a);
  assert.equal(checking.status, "checking");
  const read = {
    status: 200,
    accountId: "a",
    screen: "notifications",
    scope: a.notices.scope,
  } as const;
  assert.equal(
    restored.complete(b, checking.check, read).view.status,
    "ignored",
  );
  assert.equal(
    restored.complete(a, checking.check, { ...read, scope: b.notices.scope })
      .view.status,
    "unavailable",
  );
  const retry = restored.resume(a);
  assert.equal(retry.status, "checking");
  const opened = restored.complete(a, retry.check, read);
  assert.deepEqual(opened.view, {
    status: "open",
    destination: { screen: "notifications" },
  });
  await opened.saved;
  assert.equal(await storage.read(), null);
});

test("D57-148 notification intents expire at the same 30-minute boundary", async () => {
  const { store, advance } = setup();
  await store.capture(`${webOrigin}/thong-bao`).saved;
  const a = shell("a");
  assert.ok(a.notices.scope);
  const pending = store.resume(a);
  assert.equal(pending.status, "checking");
  advance(ttl);
  assert.equal(
    store.complete(a, pending.check, {
      status: 200,
      screen: "notifications",
      accountId: "a",
      scope: a.notices.scope,
    }).view.status,
    "expired",
  );
});

test("D57-148 removes persisted intent when the app reaches its timer without signing in", async () => {
  const { store, advance, storage } = setup();
  await store.capture(path).saved;
  assert.ok(await storage.read());
  advance(ttl);
  await store.expireIfDue();
  assert.equal(await storage.read(), null);
  assert.equal(store.remainingMs(), 0);
});

test("D57-148 holds the intent across login and restart, hides it from the wrong account and checks the right one", async () => {
  const { store, makeStore, storage } = setup();
  await store.capture(path, "a").saved;
  assert.equal(store.resume(createMobileShell()).status, "sign-in");
  const restarted = makeStore();
  await restarted.restore();
  const wrong = restarted.resume(shell("b"));
  assert.equal(wrong.status, "wrong-account");
  assert.deepEqual(wrong.action, {
    id: "switch-account",
    label: "Đổi tài khoản",
  });
  assert.doesNotMatch(JSON.stringify(wrong), /00000000/);

  const a = shell("a");
  const checking = restarted.resume(a);
  assert.equal(checking.status, "checking");
  assert.equal(checking.check.contractId, contractId);
  const result = {
    status: 200,
    contractId,
    accountId: "a",
    relationship: "landlord",
  } as const;
  assert.equal(
    restarted.complete(shell("b"), checking.check, result).view.status,
    "ignored",
  );
  const opened = restarted.complete(a, checking.check, result);
  assert.deepEqual(opened.view, {
    status: "open",
    destination: { screen: "S12", contractId, workspace: "landlord" },
  });
  await opened.saved;
  assert.equal(await storage.read(), null);
  assert.equal(
    restarted.complete(a, checking.check, result).view.status,
    "ignored",
  );
});

test("D57-148 expires at 30 minutes including pending lookups, and duplicate delivery never renews it", async () => {
  const { store, advance, storage } = setup();
  await store.capture(path).saved;
  advance(ttl - 1);
  assert.equal(store.capture(path).saved, null);
  const a = shell("a");
  const check = store.resume(a);
  assert.equal(check.status, "checking");
  advance(1);
  const late = store.complete(a, check.check, {
    status: 200,
    accountId: "a",
    contractId,
    relationship: "tenant",
  });
  assert.equal(late.view.status, "expired");
  await late.saved;
  assert.equal(await storage.read(), null);
  assert.equal(store.resume(a).status, "expired");
});

test("D57-148 access denial, inaccessible workspaces and source states lead to safe recovery", () => {
  for (const [status, relationship, expected] of [
    [403, "tenant", "denied"],
    [404, "tenant", "unavailable"],
    ["expired", "tenant", "expired"],
    [200, "landlord", "denied"],
    [401, "tenant", "sign-in"],
  ] as const) {
    const { store } = setup();
    store.capture(path);
    const a = shell("a", ["TENANT"]);
    const checking = store.resume(a);
    assert.equal(checking.status, "checking");
    const { view } = store.complete(a, checking.check, {
      status,
      accountId: "a",
      contractId,
      relationship,
    });
    assert.equal(view.status, expected);
    assert.doesNotMatch(JSON.stringify(view), /00000000/);
    if (view.status !== "sign-in") {
      assert.deepEqual(view.home, {
        id: "workspace-home",
        workspace: "tenant",
        label: "Về màn hình chính",
      });
    }
  }
});

test("D57-148 drops expired persisted intents and rejects a late response after replacement", async () => {
  const { store, makeStore, advance, storage } = setup();
  await store.capture(path).saved;
  const a = shell("a");
  const original = store.resume(a);
  assert.equal(original.status, "checking");
  const replacementId = "00000000-0000-4000-8000-000000000003";
  await store.capture(`/contracts/${replacementId}`).saved;
  assert.equal(
    store.complete(a, original.check, {
      status: 200,
      accountId: "a",
      contractId,
      relationship: "tenant",
    }).view.status,
    "ignored",
  );
  const checking = store.resume(a);
  assert.equal(checking.status, "checking");
  assert.equal(checking.check.contractId, replacementId);
  advance(ttl);
  const restarted = makeStore();
  await restarted.restore();
  assert.equal(restarted.resume(a).status, "expired");
  assert.equal(await storage.read(), null);
});

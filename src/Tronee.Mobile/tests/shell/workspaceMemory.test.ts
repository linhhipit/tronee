import assert from "node:assert/strict";
import test from "node:test";

import {
  createMobileShell,
  getMobileShellView,
  updateMobileShell as update,
  type MobileShellProjection,
  type MobileShellState,
} from "../../src/shell/navigation.ts";
import { createWorkspaceMemory } from "../../src/shell/workspaceMemory.ts";

const projection = {
  capabilities: ["LANDLORD"],
  permissions: {
    tenant: ["rental.read", "chat.read"],
    landlord: [
      "rental.read",
      "property.read",
      "contract.read",
      "invoice.read",
      "profile.read",
      "chat.read",
      "assistant.read",
    ],
  },
} satisfies MobileShellProjection;
const renter = { ...projection, capabilities: ["TENANT"] };
const landlord = { type: "switch-mode", mode: "landlord" } as const;
const tenant = { type: "switch-mode", mode: "tenant" } as const;

function fakeStorage() {
  const values = new Map<string, string>();
  const writes: string[][] = [];
  return {
    writes,
    read: async (device: string, account: string) =>
      values.get(JSON.stringify([device, account])) ?? null,
    write: async (device: string, account: string, workspace: string) => {
      writes.push([device, account, workspace]);
      values.set(JSON.stringify([device, account]), workspace);
    },
  };
}

function begin(accountId: string, previous = createMobileShell()) {
  const state = update(previous, { type: "session-changed", accountId });
  assert.equal(state.access.status, "checking");
  return { state, request: state.access.request };
}

async function signIn(
  memory: ReturnType<typeof createWorkspaceMemory>,
  account: string,
  access = projection,
) {
  const { state, request } = begin(account);
  return update(state, await memory.restoreAccess(request, access));
}

test("D57-150 exposes the five landlord tabs and persistent entries", () => {
  const { state, request } = begin("a");
  const initial = update(state, {
    type: "access-resolved",
    request,
    projection,
  });
  assert.equal(initial.mode, "tenant");
  const owner = update(initial, landlord);
  const overview = getMobileShellView(owner);
  assert.deepEqual(overview.tabs, [
    { id: "overview", label: "Tổng quan" },
    { id: "property", label: "Khu trọ" },
    { id: "contracts", label: "Hợp đồng" },
    { id: "finance", label: "Thu chi" },
    { id: "account", label: "Tài khoản" },
  ]);
  assert.deepEqual(overview.persistentEntries, [
    { id: "chat", label: "Tin nhắn" },
    { id: "notifications", label: "Thông báo" },
  ]);
  assert.deepEqual(overview.assistant, {
    id: "assistant",
    label: "Trợ lý AI",
    context: "overview",
    capabilities: ["read"],
  });
  const account = getMobileShellView(
    update(owner, { type: "select-tab", tab: "account" }),
  );
  assert.deepEqual(account.persistentEntries, overview.persistentEntries);
  assert.equal(account.assistant, null);
  const denied = update(state, {
    type: "access-resolved",
    request,
    projection: {
      ...projection,
      permissions: { landlord: ["payment.read", "assistant.execute"] },
    },
  });
  const limited = getMobileShellView(update(denied, landlord));
  assert.deepEqual(
    limited.tabs.map(({ id }) => id),
    ["finance"],
  );
  assert.deepEqual(
    limited.persistentEntries.map(({ id }) => id),
    ["notifications"],
  );
  assert.equal(limited.assistant, null);
});

test("D57-146 remembers an explicit choice only for its device and account", async () => {
  const storage = fakeStorage();
  const phone = createWorkspaceMemory(storage, "phone");
  const first = await signIn(phone, "a");
  assert.equal(first.mode, "tenant");
  const selected = phone.apply(first, landlord);
  assert.equal(selected.state.mode, "landlord");
  await selected.saved;
  const restart = createWorkspaceMemory(storage, "phone");
  assert.equal((await signIn(restart, "a")).mode, "landlord");
  assert.equal((await signIn(restart, "b")).mode, "tenant");
  assert.equal(
    (await signIn(createWorkspaceMemory(storage, "tablet"), "a")).mode,
    "tenant",
  );
  const revoked = await signIn(restart, "a", renter);
  assert.equal(revoked.mode, "tenant");
  assert.equal(restart.apply(revoked, landlord).saved, null);
  assert.deepEqual(storage.writes, [["phone", "a", "landlord"]]);
});

test("D57-146 approval keeps the current task and offers an explicit switch", async () => {
  const storage = fakeStorage();
  const memory = createWorkspaceMemory(storage, "phone");
  const { state, request } = begin("a");
  const signedIn = update(state, await memory.restoreAccess(request, renter));
  const working = update(signedIn, { type: "select-tab", tab: "rental-work" });
  const approval = {
    type: "landlord-approval-received",
    request,
    projection,
  } as const;
  const approved = update(working, approval);
  assert.equal(approved.mode, "tenant");
  assert.equal(approved.history, working.history);
  assert.equal(approved.navigationEpoch, working.navigationEpoch);
  assert.deepEqual(storage.writes, []);
  const choice = getMobileShellView(approved).landlordApproval;
  assert.deepEqual(choice, { label: "Chuyển sang Chủ trọ", action: landlord });
  assert.ok(choice);
  const chosen = memory.apply(approved, choice.action);
  assert.equal(chosen.state.mode, "landlord");
  await chosen.saved;
  assert.deepEqual(storage.writes, [["phone", "a", "landlord"]]);
  const switchedAccount = begin("b", approved).state;
  assert.equal(update(switchedAccount, approval), switchedAccount);
});

test("D57-146 late hydration is ignored and rapid selections persist in order", async () => {
  const storage = fakeStorage();
  let release: () => void = () => {};
  const barrier = new Promise<void>((resolve) => {
    release = resolve;
  });
  const memory = createWorkspaceMemory(
    {
      ...storage,
      async write(device, account, workspace) {
        if (workspace === "landlord") await barrier;
        await storage.write(device, account, workspace);
      },
    },
    "phone",
  );
  const a = await signIn(memory, "a");
  const first = memory.apply(a, landlord);
  const final = memory.apply(first.state, tenant);
  const pending = begin("a");
  const restore = memory.restoreAccess(pending.request, projection);
  const different = begin("b", pending.state).state;
  release();
  await Promise.all([first.saved, final.saved]);
  assert.equal(update(pending.state, await restore).mode, "tenant");
  assert.equal(update(different, await restore), different);
  assert.deepEqual(storage.writes, [
    ["phone", "a", "landlord"],
    ["phone", "a", "tenant"],
  ]);
});

test("D57-146 storage failure or an invalid legacy value falls back safely", async () => {
  const base = fakeStorage();
  const memory = createWorkspaceMemory(
    {
      async read(_device, account) {
        if (account === "broken") throw new Error("offline");
        return "admin";
      },
      write: base.write,
    },
    "phone",
  );
  for (const account of ["broken", "unknown"]) {
    const signedIn: MobileShellState = await signIn(memory, account);
    assert.equal(signedIn.mode, "tenant");
  }
});

const approvalPermissionChanges = [
  {
    description: "expands existing landlord permissions",
    before: ["property.read"],
    after: ["property.read", "contract.read", "chat.read", "assistant.draft"],
    tabs: ["property", "contracts"],
    entries: ["chat", "notifications"],
    assistant: {
      id: "assistant",
      label: "Trợ lý AI",
      context: "property",
      capabilities: ["draft"],
    },
  },
  {
    description: "narrows existing landlord permissions",
    before: projection.permissions.landlord,
    after: ["property.read"],
    tabs: ["property"],
    entries: ["notifications"],
    assistant: null,
  },
];

for (const change of approvalPermissionChanges) {
  test(`D57-146 Bot review: approval ${change.description} in the same tenant session`, async () => {
    const storage = fakeStorage();
    const memory = createWorkspaceMemory(storage, "phone");
    const active = await signIn(memory, "a", {
      ...projection,
      permissions: { ...projection.permissions, landlord: change.before },
    });
    assert.equal(active.access.status, "ready");
    const working = update(active, { type: "select-tab", tab: "rental-work" });
    const before = getMobileShellView(working);
    const { state: approved, saved } = memory.apply(working, {
      type: "landlord-approval-received",
      request: active.access.request,
      projection: {
        capabilities: ["LANDLORD"],
        permissions: { tenant: [], landlord: change.after },
      },
    });

    assert.equal(saved, null);
    assert.deepEqual(storage.writes, []);
    assert.equal(approved.mode, "tenant");
    assert.equal(approved.access, working.access);
    assert.equal(approved.history, working.history);
    assert.equal(approved.navigationEpoch, working.navigationEpoch);
    assert.equal(approved.notices.scope, working.notices.scope);
    assert.deepEqual(getMobileShellView(approved), {
      ...before,
      landlordApproval: { label: "Chuyển sang Chủ trọ", action: landlord },
    });

    const chosen = memory.apply(approved, landlord);
    assert.equal(chosen.state.mode, "landlord");
    await chosen.saved;
    assert.deepEqual(storage.writes, [["phone", "a", "landlord"]]);
    const view = getMobileShellView(chosen.state);
    assert.deepEqual(
      view.persistentEntries.map(({ id }) => id),
      change.entries,
    );
    assert.deepEqual(view.assistant, change.assistant);
    assert.deepEqual(
      view.tabs.map(({ id }) => id),
      change.tabs,
    );
  });
}

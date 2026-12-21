import assert from "node:assert/strict";
import test from "node:test";

import {
  createMobileShell,
  getMobileShellView,
  updateMobileShell as update,
  type MobileShellProjection,
  type MobileShellState,
} from "../../src/shell/navigation.ts";

const landlordProjection = {
  capabilities: ["LANDLORD"],
  permissions: {
    landlord: [
      "viewing.read",
      "property.read",
      "contract.read",
      "invoice.read",
      "chat.read",
      "profile.read",
    ],
    tenant: ["rental.read", "chat.read", "profile.read"],
  },
} satisfies MobileShellProjection;

const tenantProjection = {
  capabilities: ["TENANT"],
  permissions: { tenant: ["rental.read", "chat.read"] },
} satisfies MobileShellProjection;

const back = { type: "back" } as const;
const openTenant = { type: "switch-mode", mode: "tenant" } as const;
const openLandlord = { type: "switch-mode", mode: "landlord" } as const;
const openChat = { type: "select-tab", tab: "chat" } as const;
const openProperty = { type: "select-tab", tab: "property" } as const;
const openContracts = { type: "select-tab", tab: "contracts" } as const;
const signIn = { type: "open-sign-in" } as const;

function changeAccount(state: MobileShellState, accountId: string | null) {
  return update(state, { type: "session-changed", accountId });
}

function accessRequest(state: MobileShellState) {
  assert.equal(state.access.status, "checking");
  return state.access.request;
}

function resolveAccess(
  state: MobileShellState,
  projection: MobileShellProjection,
  rememberedMode?: "landlord",
) {
  return update(state, {
    type: "access-resolved",
    request: accessRequest(state),
    projection,
    rememberedMode,
  });
}

function withAccess(projection: MobileShellProjection) {
  return resolveAccess(
    changeAccount(createMobileShell(), "account-a"),
    projection,
    "landlord",
  );
}

function tabIds(state: MobileShellState) {
  return getMobileShellView(state).tabs.map(({ id }) => id);
}

test("AUTH-04 landlord can rent with either capability projection and Vietnamese IA labels", () => {
  for (const capabilities of [["LANDLORD"], ["TENANT", "LANDLORD", "FUTURE"]]) {
    const landlord = withAccess({ ...landlordProjection, capabilities });
    assert.equal(landlord.mode, "landlord");
    assert.deepEqual(
      landlord.workspaces.map(({ label }) => label),
      ["Chủ trọ", "Người thuê"],
    );
    assert.deepEqual(getMobileShellView(landlord).tabs, [
      { id: "overview", label: "Tổng quan" },
      { id: "property", label: "Khu trọ" },
      { id: "contracts", label: "Hợp đồng" },
      { id: "finance", label: "Thu chi" },
      { id: "account", label: "Tài khoản" },
    ]);
    const tenant = update(landlord, openTenant);
    assert.equal(tenant.mode, "tenant");
    assert.deepEqual(getMobileShellView(tenant).tabs, [
      { id: "find", label: "Khám phá" },
      { id: "rental-work", label: "Việc thuê" },
      { id: "chat", label: "Tin nhắn" },
      { id: "account", label: "Tài khoản" },
    ]);
  }
});

test("AUTH-01 a tenant cannot enter landlord workspace even with landlord read grants", () => {
  const tenant = withAccess({
    ...landlordProjection,
    capabilities: ["TENANT"],
  });
  assert.deepEqual(
    tenant.workspaces.map(({ mode }) => mode),
    ["tenant"],
  );
  assert.equal(update(tenant, openLandlord), tenant);
  assert.equal(update(tenant, openProperty), tenant);
});

test("AUTH-04 and PROP-01 expose landlord navigation after the active account receives a new projection", () => {
  const tenant = withAccess(tenantProjection);
  const checking = update(tenant, { type: "refresh-access" });
  assert.equal(update(checking, openLandlord), checking);

  const approved = resolveAccess(checking, landlordProjection);
  assert.equal(approved.mode, "tenant");
  assert.deepEqual(approved.history, ["find"]);
  const landlord = update(approved, openLandlord);
  assert.equal(landlord.mode, "landlord");
  assert.ok(tabIds(landlord).includes("property"));
  assert.equal(update(landlord, back), landlord);
});

test("matching read permissions apply only in their workspace", () => {
  const ownerOnly = withAccess({
    capabilities: ["LANDLORD"],
    permissions: {
      landlord: ["property.read", "contract.read", "chat.read"],
      tenant: ["viewing.read"],
    },
  });
  assert.deepEqual(tabIds(ownerOnly), ["property", "contracts"]);
  const renter = update(ownerOnly, openTenant);
  assert.deepEqual(tabIds(renter), ["find", "rental-work"]);
  assert.equal(update(renter, openChat), renter);

  const lookalikeGrants = withAccess({
    capabilities: ["LANDLORD", "ADMIN"],
    permissions: {
      landlord: [
        "Property.read",
        "property.room.write",
        "contract.sign",
        "chat.member.read",
        "profile.write",
        "admin.property.review",
      ],
    },
  });
  assert.deepEqual(tabIds(lookalikeGrants), []);
  assert.equal(update(lookalikeGrants, openContracts), lookalikeGrants);
});

test("an unknown capability and Admin alone expose no customer workspace", () => {
  const state = withAccess({
    ...landlordProjection,
    capabilities: ["ADMIN", "landlord", "FUTURE"],
  });
  assert.equal(getMobileShellView(state).notice?.status, "unavailable");
  assert.equal(getMobileShellView(state).active, null);
  assert.deepEqual(state.workspaces, []);
});

test("unresolved scoped access differs from resolved empty access", () => {
  for (const permissions of [undefined, {}, { tenant: ["chat.read"] }]) {
    const state = withAccess({ capabilities: ["LANDLORD"], permissions });
    assert.deepEqual(getMobileShellView(state), {
      tabs: [],
      active: null,
      canGoBack: false,
      notice: { status: "pending", label: "Đang xác định quyền truy cập" },
      persistentEntries: [],
      assistant: null,
      landlordApproval: null,
    });
  }
  const resolved = withAccess({
    capabilities: ["LANDLORD"],
    permissions: { landlord: [], tenant: [] },
  });
  assert.deepEqual(getMobileShellView(resolved).notice, {
    status: "empty",
    label: "Chưa có mục nào để hiển thị",
  });
  const tenant = update(resolved, openTenant);
  assert.deepEqual(tabIds(tenant), ["find"]);
  assert.equal(getMobileShellView(tenant).notice, null);

  const pendingTenant = update(
    withAccess({
      capabilities: ["LANDLORD"],
      permissions: { landlord: ["chat.read"] },
    }),
    openTenant,
  );
  assert.deepEqual(tabIds(pendingTenant), ["find"]);
  assert.equal(getMobileShellView(pendingTenant).notice?.status, "pending");
  assert.equal(update(pendingTenant, openChat), pendingTenant);
});

test("both platform adapters can use Back for the guest sign-in step", () => {
  const guest = changeAccount(createMobileShell(), null);
  assert.deepEqual(getMobileShellView(guest).tabs, [
    { id: "find", label: "Khám phá" },
  ]);
  assert.equal(update(guest, openChat), guest);
  const signingIn = update(guest, signIn);
  assert.equal(getMobileShellView(signingIn).active, "sign-in");
  assert.equal(update(signingIn, signIn), signingIn);
  assert.deepEqual(update(signingIn, back), guest);
  assert.equal(update(guest, back), guest);
});

test("Back follows visible tabs and stops at the current workspace root", () => {
  const root = withAccess(landlordProjection);
  const property = update(root, openProperty);
  const contracts = update(property, openContracts);
  assert.equal(getMobileShellView(contracts).canGoBack, true);
  assert.deepEqual(update(contracts, openProperty), property);
  assert.deepEqual(update(contracts, back), property);
  assert.deepEqual(update(property, back), root);
  assert.equal(update(root, back), root);
});

test("switching mode clears Back history across both workspaces", () => {
  const landlordContracts = update(
    withAccess(landlordProjection),
    openContracts,
  );
  const tenant = update(landlordContracts, openTenant);
  assert.deepEqual(tenant.history, ["find"]);
  assert.equal(tenant.navigationEpoch, landlordContracts.navigationEpoch + 1);
  assert.equal(update(tenant, back), tenant);

  const returned = update(update(tenant, openChat), openLandlord);
  assert.deepEqual(returned.history, ["overview"]);
  assert.equal(returned.navigationEpoch, tenant.navigationEpoch + 1);
  assert.equal(update(returned, back), returned);
});

test("switching accounts clears tabs and history and drops the previous account response", () => {
  const accountA = changeAccount(createMobileShell(), "account-a");
  const aRequest = accessRequest(accountA);
  const aChat = update(resolveAccess(accountA, landlordProjection), openChat);
  const refreshingA = update(aChat, { type: "refresh-access" });
  const bPending = changeAccount(refreshingA, "account-b");
  assert.equal(bPending.navigationEpoch, refreshingA.navigationEpoch + 1);
  assert.deepEqual(bPending.history, []);
  assert.deepEqual(tabIds(bPending), []);
  assert.equal(update(bPending, openChat), bPending);
  assert.equal(update(bPending, back), bPending);

  for (const request of [aRequest, accessRequest(refreshingA)]) {
    const stale = {
      type: "access-resolved",
      request,
      projection: landlordProjection,
    } as const;
    assert.equal(update(bPending, stale), bPending);
    const b = resolveAccess(bPending, tenantProjection);
    assert.equal(update(b, stale), b);
    assert.deepEqual(b.history, ["find"]);
    assert.equal(update(b, openProperty), b);
    assert.equal(update(b, back), b);
  }
});

test("an older request for the same account cannot restore access after A to B to A", () => {
  const firstA = changeAccount(createMobileShell(), "account-a");
  const accountB = changeAccount(firstA, "account-b");
  const secondA = changeAccount(accountB, "account-a");
  const current = accessRequest(secondA);
  assert.notEqual(accessRequest(firstA), current);

  for (const request of [
    accessRequest(firstA),
    accessRequest(accountB),
    { ...current },
  ]) {
    assert.equal(
      update(secondA, { type: "access-unavailable", request }),
      secondA,
    );
    assert.equal(
      update(secondA, {
        type: "access-resolved",
        request,
        projection: landlordProjection,
      }),
      secondA,
    );
  }
  assert.deepEqual(resolveAccess(secondA, tenantProjection).history, ["find"]);
});

test("refresh keeps an eligible chosen mode but discards history and revoked tab access", () => {
  const rented = update(
    update(withAccess(landlordProjection), openTenant),
    openChat,
  );
  const checking = update(rented, { type: "refresh-access" });
  assert.equal(checking.navigationEpoch, rented.navigationEpoch + 1);
  assert.deepEqual(checking.history, []);
  assert.equal(getMobileShellView(checking).notice?.status, "pending");

  const refreshed = resolveAccess(checking, {
    capabilities: ["LANDLORD"],
    permissions: { landlord: ["property.read"], tenant: [] },
  });
  assert.equal(refreshed.mode, "tenant");
  assert.deepEqual(refreshed.history, ["find"]);
  assert.equal(update(refreshed, openChat), refreshed);

  const landlord = update(refreshed, openLandlord);
  const revoked = resolveAccess(
    update(landlord, { type: "refresh-access" }),
    tenantProjection,
  );
  assert.equal(revoked.mode, "tenant");
  assert.equal(update(revoked, openProperty), revoked);
});

test("failed recovery can retry but late and duplicate completions are ignored", () => {
  const checking = changeAccount(createMobileShell(), "account-a");
  const request = accessRequest(checking);
  const failure = { type: "access-unavailable", request } as const;
  const failed = update(checking, failure);
  assert.equal(getMobileShellView(failed).notice?.status, "unavailable");
  assert.deepEqual(failed.history, []);

  const retry = update(failed, { type: "refresh-access" });
  const newerRetry = update(retry, { type: "refresh-access" });
  assert.equal(update(newerRetry, failure), newerRetry);
  assert.equal(
    update(newerRetry, {
      type: "access-resolved",
      request: accessRequest(retry),
      projection: landlordProjection,
    }),
    newerRetry,
  );
  const restored = resolveAccess(newerRetry, landlordProjection);
  assert.equal(getMobileShellView(restored).active, "find");
  assert.equal(
    update(restored, {
      type: "access-resolved",
      request: accessRequest(newerRetry),
      projection: tenantProjection,
    }),
    restored,
  );
});

test("sign-out and cold start restore only roots and never reuse the old access request", () => {
  const checking = changeAccount(createMobileShell(), "account-a");
  const contracts = update(
    resolveAccess(checking, landlordProjection, "landlord"),
    openContracts,
  );
  const signedOut = changeAccount(contracts, null);
  const oldResult = {
    type: "access-resolved",
    request: accessRequest(checking),
    projection: landlordProjection,
  } as const;
  assert.equal(update(signedOut, oldResult), signedOut);
  assert.equal(update(signedOut, back), signedOut);
  assert.deepEqual(signedOut.history, ["find"]);

  const coldStart = createMobileShell();
  assert.deepEqual(getMobileShellView(coldStart), {
    tabs: [],
    active: null,
    canGoBack: false,
    notice: { status: "pending", label: "Đang xác định quyền truy cập" },
    persistentEntries: [],
    assistant: null,
    landlordApproval: null,
  });
  const resuming = changeAccount(coldStart, "account-a");
  assert.equal(update(resuming, oldResult), resuming);
  const recovered = resolveAccess(resuming, landlordProjection);
  assert.deepEqual(recovered.history, ["find"]);
  assert.equal(update(recovered, back), recovered);
});

test("view metadata can be copied or decorated without changing later views", () => {
  const guest = changeAccount(createMobileShell(), null);
  const first = getMobileShellView(guest);
  const tab = first.tabs[0];
  assert.ok(tab);
  tab.label = "Changed display label";
  assert.equal(getMobileShellView(guest).tabs[0]?.label, "Khám phá");

  const pending = createMobileShell();
  assert.notEqual(
    getMobileShellView(pending).notice,
    getMobileShellView(pending).notice,
  );
});

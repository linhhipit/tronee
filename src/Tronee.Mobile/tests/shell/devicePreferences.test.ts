import assert from "node:assert/strict";
import test from "node:test";

import {
  createMobileShell,
  updateMobileShell,
} from "../../src/shell/navigation.ts";
import { createWorkspaceMemory } from "../../src/shell/workspaceMemory.ts";
import { loadShellFixture } from "./loadShellFixture.ts";

const origin = "https://api.example.invalid";
const accountId = "00000000-0000-4000-8000-000000000001";
const contractId = "00000000-0000-4000-8000-000000000002";
const fileName = Buffer.from(origin).toString("hex");
const cacheDirectory = "file:///cache/";
const documentDirectory = "file:///documents/";

function fixture() {
  const disk = new Map<string, string>();
  let failDocumentWrite = false;
  const files = {
    documentDirectory,
    cacheDirectory,
    async getInfoAsync(uri: string) {
      return { exists: disk.has(uri) };
    },
    async readAsStringAsync(uri: string) {
      const value = disk.get(uri);
      assert.notEqual(value, undefined);
      return value!;
    },
    async writeAsStringAsync(uri: string, value: string) {
      if (failDocumentWrite && uri.startsWith(documentDirectory)) {
        throw new Error("Không thể ghi thiết bị thử");
      }
      disk.set(uri, value);
    },
    async deleteAsync(uri: string) {
      disk.delete(uri);
    },
  };
  const { createDevicePreferences } = loadShellFixture<
    typeof import("../../src/shell/devicePreferences.ts")
  >("devicePreferences.ts", {
    expo: { requireOptionalNativeModule: () => files },
  });
  return {
    disk,
    create: () => createDevicePreferences(origin),
    failDocumentWrite: (value: boolean) => {
      failDocumentWrite = value;
    },
    evictCache: () => {
      for (const path of disk.keys()) {
        if (path.startsWith(cacheDirectory)) disk.delete(path);
      }
    },
  };
}

async function signedIn(memory: ReturnType<typeof createWorkspaceMemory>) {
  const state = updateMobileShell(createMobileShell(), {
    type: "session-changed",
    accountId,
  });
  assert.equal(state.access.status, "checking");
  const action = await memory.restoreAccess(state.access.request, {
    capabilities: ["TENANT", "LANDLORD"],
    permissions: { landlord: [], tenant: [] },
  });
  return updateMobileShell(state, action);
}

test("AUTH-09 restores the selected Landlord workspace after clearing the OS cache", async () => {
  const device = fixture();
  const memory = createWorkspaceMemory(device.create().workspaces, "device");
  const firstLogin = await signedIn(memory);
  assert.equal(firstLogin.mode, "tenant");
  const selected = memory.apply(firstLogin, {
    type: "switch-mode",
    mode: "landlord",
  });
  assert.equal(selected.state.mode, "landlord");
  assert.ok(selected.saved);
  await selected.saved;

  device.evictCache();
  const nextLogin = await signedIn(
    createWorkspaceMemory(device.create().workspaces, "device"),
  );
  assert.equal(nextLogin.mode, "landlord");
});

test("AUTH-09 migrates legacy preferences once and keeps pending links across cache eviction", async () => {
  const fixtureDevice = fixture();
  const workspaceKey = "tronee-" + fileName + "-workspace-" + accountId;
  const linkKey = "tronee-" + fileName + "-pending-link.json";
  const intent = { contractId, capturedAt: 1000, expectedAccountId: accountId };
  fixtureDevice.disk.set(cacheDirectory + workspaceKey, "landlord");
  fixtureDevice.disk.set(cacheDirectory + linkKey, JSON.stringify(intent));

  const migrated = fixtureDevice.create();
  assert.equal(await migrated.workspaces.read("device", accountId), "landlord");
  assert.deepEqual(await migrated.links.read(), intent);
  assert.equal(fixtureDevice.disk.has(cacheDirectory + workspaceKey), false);
  assert.equal(fixtureDevice.disk.has(cacheDirectory + linkKey), false);

  fixtureDevice.evictCache();
  const restarted = fixtureDevice.create();
  assert.deepEqual(await restarted.links.read(), intent);
  assert.equal(
    await restarted.workspaces.read("device", accountId),
    "landlord",
  );
});

test("Device preferences preserve legacy data if migration fails and clear obsolete flags in both locations", async () => {
  const device = fixture();
  const linkKey = "tronee-" + fileName + "-pending-link.json";
  const flagKey = "tronee-" + fileName + "-signed-in";
  const intent = { contractId, capturedAt: 1000, expectedAccountId: accountId };
  device.disk.set(cacheDirectory + linkKey, JSON.stringify(intent));
  device.disk.set(cacheDirectory + flagKey, "yes");
  device.disk.set(documentDirectory + flagKey, "yes");
  const preferences = device.create();
  device.failDocumentWrite(true);
  assert.deepEqual(await preferences.links.read(), intent);
  assert.ok(device.disk.has(cacheDirectory + linkKey));
  device.failDocumentWrite(false);
  await Promise.all([preferences.links.read(), preferences.links.write(null)]);
  assert.equal(await device.create().links.read(), null);
  await preferences.clearLegacyRestoreFlag();
  assert.equal(device.disk.has(cacheDirectory + flagKey), false);
  assert.equal(device.disk.has(documentDirectory + flagKey), false);
});

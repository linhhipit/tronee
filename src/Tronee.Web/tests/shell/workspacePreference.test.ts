import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  createWorkspaceStorage,
  resolveWorkspace,
  selectWorkspace,
} from '../../src/shell/workspacePreference.ts';
import type { ShellSession } from '../../src/shell/navigation.ts';

const dual: ShellSession = {
  kind: 'customer',
  capabilities: ['TENANT', 'LANDLORD'],
  destinations: { tenant: [], landlord: [] },
};
const tenant: ShellSession = { ...dual, capabilities: ['TENANT'] };

function device() {
  const entries = new Map<string, string>();
  return createWorkspaceStorage({
    getItem: (key) => entries.get(key) ?? null,
    setItem: (key, value) => {
      entries.set(key, value);
    },
  });
}

test('D57-146 restores only an explicit preference on the same browser and account', () => {
  const browser = device();
  assert.equal(resolveWorkspace(dual, 'account-a', browser), 'tenant');
  assert.equal(
    selectWorkspace(dual, 'account-a', browser, 'landlord'),
    'landlord',
  );
  assert.equal(resolveWorkspace(dual, 'account-a', browser), 'landlord');
  assert.equal(resolveWorkspace(dual, 'account-b', browser), 'tenant');
  assert.equal(resolveWorkspace(dual, 'account-a', device()), 'tenant');
});

test('D57-146 preserves the active workspace on approval and falls back on revocation', () => {
  const browser = device();
  assert.equal(resolveWorkspace(tenant, 'account-a', browser), 'tenant');
  assert.equal(
    resolveWorkspace(dual, 'account-a', browser, 'tenant'),
    'tenant',
  );
  assert.equal(browser.read('account-a'), null);
  selectWorkspace(dual, 'account-a', browser, 'landlord');
  assert.equal(
    resolveWorkspace(tenant, 'account-a', browser, 'landlord'),
    'tenant',
  );
  assert.equal(selectWorkspace(tenant, 'account-a', browser, 'admin'), null);
  assert.equal(browser.read('account-a'), 'landlord');
});

test('D57-147 uses a temporary workspace without modifying the explicit preference', () => {
  const browser = device();
  selectWorkspace(dual, 'account-a', browser, 'tenant');
  assert.equal(
    resolveWorkspace(dual, 'account-a', browser, 'landlord'),
    'landlord',
  );
  assert.equal(resolveWorkspace(dual, 'account-a', browser), 'tenant');
});

test('D57-146 handles blocked browser storage and unsupported values', () => {
  const browser = createWorkspaceStorage({
    getItem: () => 'unexpected',
    setItem: () => {
      throw new Error('storage blocked');
    },
  });
  assert.equal(resolveWorkspace(dual, 'account-a', browser), 'tenant');
  assert.equal(
    selectWorkspace(dual, 'account-a', browser, 'landlord'),
    'landlord',
  );
  assert.equal(createWorkspaceStorage(null).read('account-a'), null);
});

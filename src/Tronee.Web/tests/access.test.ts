import assert from 'node:assert/strict';
import { test } from 'node:test';
import { adminMfaPath } from '../src/features/access/adminMfaApi.ts';
import './access/adminMfa.test.ts';

test('the MFA page is a page of the account, so a session check keeps it', async () => {
  const { featureRoutes } = await import('../src/routing/features.tsx');
  const covered = featureRoutes.at(-1)!.children!;
  assert.ok(covered.some(({ path }) => path === adminMfaPath));
});

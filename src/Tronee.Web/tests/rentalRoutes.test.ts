import assert from 'node:assert/strict';
import { test } from 'node:test';
import { loadTsx } from './identity/dom.ts';
import './identity/app.ts';

test('rental pages are pages of the account and serve their menu items', async () => {
  loadTsx();
  const { featurePaths, featureRoutes } =
    await import('../src/routing/features.tsx');
  const covered = featureRoutes.at(-1)!.children!.map(({ path }) => path);
  for (const path of [
    '/yeu-cau-thue/gui/:propertyId',
    '/yeu-cau-thue/gui/:propertyId/phong/:roomId',
    '/yeu-cau-thue/:requestId',
    '/chu-tro/yeu-cau-thue/:requestId',
    featurePaths['rental-journey'],
    featurePaths['rental-requests'],
  ])
    assert.ok(path && covered.includes(path), path);
});

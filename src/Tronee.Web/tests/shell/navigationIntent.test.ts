import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  createNavigationIntentStore,
  safeNavigationPath,
  resumeNavigationIntent,
} from '../../src/shell/navigationIntent.ts';

const id = '00000000-0000-4000-8000-0000000000ab';
const path = '/hop-dong/' + id;
const timeout = 30 * 60 * 1000;

function browserTab() {
  const data = new Map<string, string>();
  return {
    getItem: (key: string) => data.get(key) ?? null,
    setItem: (key: string, value: string) => {
      data.set(key, value);
    },
    removeItem: (key: string) => {
      data.delete(key);
    },
  };
}

test('D57-148 allows only canonical existing read destinations', () => {
  assert.equal(safeNavigationPath('/thong-bao'), '/thong-bao');
  assert.equal(safeNavigationPath('/hop-dong/' + id.toUpperCase()), path);
  for (const page of [
    '/kyc',
    '/yeu-cau-thue',
    '/yeu-cau-thue/' + id,
    '/yeu-cau-thue/gui/' + id,
    '/yeu-cau-thue/gui/' + id + '/phong/' + id,
    '/chu-tro/yeu-cau-thue',
    '/chu-tro/yeu-cau-thue/' + id,
    '/tai-san',
    '/tai-san/nop-ho-so',
    '/tai-san/' + id,
    '/tai-san/' + id + '/nop-lai',
    '/tai-san/' + id + '/phong/tao',
    '/tai-san/' + id + '/phong/' + id,
    '/tin-nhan',
    '/tin-nhan/' + id,
    '/tin-nhan/moi/' + id,
    '/tin-nhan/moi/' + id + '/phong/' + id,
    '/quan-tri/duyet-tai-san',
    '/quan-tri/duyet-tai-san/' + id,
  ])
    assert.equal(safeNavigationPath(page), page);
  for (const invalid of [
    '/quan-tri',
    '/tai-san/' + id + '/phong',
    '/tai-san/../quan-tri',
    '/tin-nhan/moi',
    '/tin-nhan/moi/' + id + '/phong',
    '/quan-tri/duyet-tai-san/',
    '/quan-tri/duyet-tai-san/1',
    '/quan-tri/duyet-tai-san/' + id + '/decision',
    '/quan-tri/duyet-tai-san/' + id + '\n',
    '/quan-tri/duyet-tai-san?offset=25',
    '/yeu-cau-thue/gui',
    '/yeu-cau-thue/gui/' + id + '/phong',
    '/chu-tro',
    '/chu-tro/yeu-cau-thue/gui/' + id,
    '//quan-tri/duyet-tai-san',
    'https://example.invalid' + path,
    '//example.invalid',
    'javascript:alert(1)',
    '/\\example.invalid',
    '/%2fexample.invalid',
    '/%252fexample.invalid',
    '/%68op-dong/' + id,
    '/a/../hop-dong/' + id,
    path + '/ky',
    path + '?redirect=other',
    path + '#action',
    path + '\n',
    '/api/hop-dong/' + id,
  ]) {
    assert.equal(safeNavigationPath(invalid), null, JSON.stringify(invalid));
  }
});

test('D57-148 holds intent through sign-in, handles a different account and expires exactly at 30 minutes', () => {
  let now = 1000;
  const storage = browserTab();
  const clock = () => now;
  const beforeLogin = createNavigationIntentStore(storage, clock);
  assert.equal(beforeLogin.remember(path, 'account-a'), true);
  const restored = createNavigationIntentStore(storage, clock);
  assert.deepEqual(resumeNavigationIntent(restored.read(), null), {
    status: 'sign-in',
  });
  assert.deepEqual(resumeNavigationIntent(restored.read(), 'account-b'), {
    status: 'switch-account',
  });
  now += timeout - 1;
  assert.equal(restored.remember(path, 'account-a'), true);
  assert.deepEqual(resumeNavigationIntent(restored.read(), 'account-a'), {
    status: 'checking',
    path,
  });
  now += 1;
  assert.deepEqual(restored.read(), { status: 'expired' });
  assert.deepEqual(restored.read(), { status: 'idle' });
});

test('D57-148 rejects tampered storage and never exposes a destination while signed out', () => {
  const store = createNavigationIntentStore(
    {
      ...browserTab(),
      getItem: () =>
        JSON.stringify({ path: '//example.invalid', createdAt: 0 }),
    },
    () => 10,
  );
  assert.deepEqual(store.read(), { status: 'idle' });
  const memory = createNavigationIntentStore(null, () => 0);
  assert.equal(memory.remember('/thong-bao'), true);
  assert.deepEqual(resumeNavigationIntent(memory.read(), null), {
    status: 'sign-in',
  });
  memory.clear();
  assert.deepEqual(memory.read(), { status: 'idle' });
});

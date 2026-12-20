import assert from 'node:assert/strict';
import { test } from 'node:test';
import { describeViewState } from '../../src/design/viewState.ts';

test('describes quiet status updates with distinct Vietnamese labels', () => {
  const labels = {
    unknown: 'Chưa xác định được trạng thái.',
    loading: 'Đang tải…',
    empty: 'Chưa có nội dung.',
    forbidden: 'Bạn không có quyền truy cập.',
    'not-found': 'Không tìm thấy nội dung.',
  };

  for (const [state, label] of Object.entries(labels)) {
    assert.equal(describeViewState(state).role, 'status');
    assert.equal(describeViewState(state).label, label);
  }
});

test('uses distinct labels and tones for conflict and error alerts', () => {
  assert.deepEqual(describeViewState('conflict'), {
    label: 'Dữ liệu đã thay đổi.',
    tone: 'warning',
    role: 'alert',
  });
  assert.deepEqual(describeViewState('error'), {
    label: 'Đã xảy ra lỗi.',
    tone: 'error',
    role: 'alert',
  });
});

test('falls back safely for unexpected values and inherited property names', () => {
  for (const state of [
    null,
    undefined,
    0,
    {},
    '',
    'FUTURE_STATE',
    '__proto__',
    'constructor',
    'hasOwnProperty',
  ]) {
    assert.deepEqual(describeViewState(state), describeViewState('unknown'));
  }
});

test('returns a fresh presentation on each call', () => {
  Object.assign(describeViewState('loading'), { label: 'Đã sửa' });

  assert.equal(describeViewState('loading').label, 'Đang tải…');
});

import assert from 'node:assert/strict';
import { test } from 'node:test';
import { IdentityError } from '../../src/features/identity/identityApi.ts';
import { propertyErrorMessage } from '../../src/features/properties/propertyApi.ts';

test('a refused room capacity names its reason', () => {
  assert.match(
    propertyErrorMessage(new IdentityError(409, 'room_capacity_committed')),
    /số người đã chốt/,
  );
});

test('only a missing or failed reply is called a connection problem', () => {
  const connection = /Không thể kết nối tới máy chủ/;
  for (const status of [400, 404, 409, 429])
    assert.doesNotMatch(
      propertyErrorMessage(new IdentityError(status, 'code_added_later')),
      connection,
    );
  assert.match(
    propertyErrorMessage(new IdentityError(500, 'code_added_later')),
    connection,
  );
  assert.match(
    propertyErrorMessage(new TypeError('Failed to fetch')),
    connection,
  );
});

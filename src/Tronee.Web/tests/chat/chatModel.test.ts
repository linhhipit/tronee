import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  listConversations,
  readErrorMessage,
  readMessages,
  sendErrorMessage,
  type Conversation,
  type Message,
} from '../../src/features/chat/chatApi.ts';
import {
  addMissing,
  addNewer,
  addOlder,
  draftFor,
  newMessagesText,
  placeName,
  placePath,
  previewText,
  refreshInbox,
  spentDraft,
  unreadText,
} from '../../src/features/chat/chatModel.ts';
import { IdentityError } from '../../src/features/identity/identityApi.ts';

const ids = (items: readonly { id: string }[]) =>
  items.map(({ id }) => id).join('');
const items = (text: string) => [...text].map((id) => ({ id }));

test('pages join in the order of the server without repeats', () => {
  // D was shown when it was sent. The next read brings C, which came before.
  assert.equal(ids(addNewer(items('ABD'), items('CD'))), 'ABCD');
  assert.equal(ids(addOlder(items('CD'), items('ABC'))), 'ABCD');
  // The answer to a send of B came after the reply C was read.
  assert.equal(ids(addMissing(items('ABC'), items('B'))), 'ABC');
  assert.equal(ids(addMissing(items('AB'), items('BC'))), 'ABC');
  const open = items('AB');
  assert.equal(addNewer(open, []), open);
});

test('a refresh of the inbox moves active conversations to the top', () => {
  const inbox = items('ABC') as unknown as Conversation[];
  const first = items('CA') as unknown as Conversation[];
  assert.equal(ids(refreshInbox(inbox, first)), 'CAB');
});

test('the same text keeps its id, other text or another place does not', () => {
  let next = 0;
  const newId = () => String(++next);
  const first = draftFor(null, 'Xin chào', '/a', newId);
  assert.equal(draftFor(first, 'Xin chào', '/a', newId), first);
  assert.equal(draftFor(first, 'Xin chào!', '/a', newId).id, '2');
  assert.equal(draftFor(first, 'Xin chào', '/b', newId).id, '3');
  assert.ok(spentDraft(new IdentityError(409, 'chat_message_id_conflict')));
  assert.ok(!spentDraft(new TypeError('offline')));
});

test('texts name the sender, the count and the place', () => {
  const last = { preview: 'Còn phòng', hasListing: false, sentAt: '' };
  assert.equal(previewText(null), 'Chưa có tin nhắn.');
  assert.equal(previewText({ ...last, isMine: true }), 'Bạn: Còn phòng');
  assert.equal(
    previewText({ ...last, preview: null, hasListing: true, isMine: false }),
    'Đã gửi một chỗ thuê.',
  );
  assert.equal(unreadText(3), '3 tin chưa đọc');
  assert.equal(unreadText(100), 'Hơn 99 tin chưa đọc');
  assert.equal(
    placeName({ propertyName: 'Nhà An', roomNumber: '101' }),
    'Phòng 101, Nhà An',
  );
  assert.equal(placePath('p', null), '/tin-dang/p');
  assert.equal(placePath('p', 'r'), '/tin-dang/p/phong/r');
  const message = (isMine: boolean, body: string | null) =>
    ({ isMine, body }) as Message;
  assert.equal(newMessagesText('An', [message(true, 'a')]), '');
  assert.equal(newMessagesText('An', [message(false, 'Có nhé')]), 'An: Có nhé');
  assert.equal(
    newMessagesText('An', [message(false, 'a'), message(false, 'b')]),
    'Có 2 tin nhắn mới từ An.',
  );
});

test('errors say what to do and never claim an unclear send', () => {
  const text = (status: number, code: string, wait = 0) =>
    sendErrorMessage(new IdentityError(status, code, wait));
  assert.match(text(409, 'chat_own_listing'), /của bạn/);
  assert.match(text(409, 'chat_listing_unavailable'), /không còn/);
  assert.match(text(429, 'chat_rate_limited', 20), /chờ 20 giây/);
  assert.match(text(429, 'chat_rate_limited', 3_000), /chờ 50 phút/);
  assert.match(text(503, 'chat_busy', 1), /chưa được gửi.*chờ 1 giây/);
  assert.match(text(400, 'chat_message_invalid'), /không quá 2000 ký tự/);
  assert.match(text(400, 'chat_message_characters_invalid'), /ký tự ẩn/);
  assert.match(text(400, 'chat_message_id_missing'), /thiếu mã tin/);
  assert.match(text(404, 'chat_rental_request_not_found'), /yêu cầu thuê/);
  assert.match(text(503, 'session_check_interrupted'), /chưa được gửi/);
  assert.match(sendErrorMessage(new TypeError('offline')), /Chưa rõ/);
  assert.match(text(500, 'request_failed'), /Chưa rõ/);
});

test('a refused read says why, any other failure says what the page says', () => {
  const text = (error: unknown) => readErrorMessage(error, 'Mất kết nối.');
  assert.match(
    text(new IdentityError(401, 'session_invalid')),
    /đăng nhập lại/,
  );
  assert.match(
    text(new IdentityError(403, 'request_failed')),
    /không có quyền/,
  );
  assert.equal(text(new IdentityError(503, 'request_failed')), 'Mất kết nối.');
  assert.equal(text(new TypeError('offline')), 'Mất kết nối.');
});

test('a page of messages is checked and unknown fields are dropped', async () => {
  const { signal } = new AbortController();
  const message = {
    id: 'm1',
    body: null,
    isMine: false,
    sentAt: '2026-12-24T03:00:00Z',
    listing: { available: false, propertyName: 'Bí mật' },
    email: 'x@example.invalid',
  };
  const page = {
    items: [message],
    olderCursor: null,
    latestCursor: 'c1',
    hasNewer: false,
  };
  const read = (value: unknown) =>
    readMessages(async () => Response.json(value), 'c', {}, signal);
  assert.deepEqual((await read(page)).items, [
    {
      id: 'm1',
      body: null,
      isMine: false,
      sentAt: '2026-12-24T03:00:00Z',
      listing: { available: false },
    },
  ]);
  for (const wrong of [
    null,
    { ...page, items: null },
    { ...page, hasNewer: 1 },
    { ...page, items: [{ ...message, sentAt: 'soon' }] },
    { ...page, items: [{ ...message, listing: { available: true } }] },
  ])
    await assert.rejects(read(wrong), { code: 'response_invalid' });
});

test('a person without a name does not hide the other conversations', async () => {
  const conversation = (id: string, title: unknown) => ({
    id,
    title,
    lastMessage: null,
    unreadCount: 0,
    activityAt: '2026-12-24T03:00:00Z',
  });
  const read = (...titles: unknown[]) =>
    listConversations(
      () =>
        Promise.resolve(
          Response.json({
            items: titles.map((title, index) =>
              conversation(`${index}`, title),
            ),
            nextCursor: null,
          }),
        ),
      null,
      new AbortController().signal,
    );

  const { items: shown } = await read('', '  ', 'Trần Thu Hà');
  assert.deepEqual(
    shown.map(({ title }) => title),
    ['Người dùng Tronee', 'Người dùng Tronee', 'Trần Thu Hà'],
  );
  await assert.rejects(read(null), IdentityError);
});

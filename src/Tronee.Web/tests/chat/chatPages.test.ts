import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import { act } from 'react';
import { openApp } from '../identity/app.ts';
import {
  change,
  installDom,
  press,
  propertyId,
  roomId,
  valueOf,
} from '../properties/support.ts';

const conversationId = 'aaaaaaaa-1111-2222-3333-444444444444';
const conversation = {
  id: conversationId,
  title: 'Trần Thu Hà',
  lastMessage: {
    preview: 'Phòng còn trống nhé',
    hasListing: false,
    isMine: false,
    sentAt: '2026-12-24T03:00:00Z',
  },
  unreadCount: 2,
  activityAt: '2026-12-24T03:00:00Z',
};
type Sent = {
  id: string;
  body: string | null;
  isMine: boolean;
  sentAt: string;
  listing: object | null;
};
const message = (id: string, body: string, isMine = false): Sent => ({
  id,
  body,
  isMine,
  sentAt: '2026-12-24T03:00:00Z',
  listing: null,
});
const tenant = {
  allowedWorkspaces: ['tenant'],
  adminPermissions: [],
  requiresAdminMfa: false,
};

// A small chat server. A cursor is the number of messages before it.
async function open(
  t: TestContext,
  path: string,
  log: Sent[] = [],
  options: { signedIn?: boolean; pageSize?: number } = {},
) {
  const { pageSize = 30, signedIn = true } = options;
  let doc: object = {};
  const api = {
    log,
    writes: [] as { path: string; body: Record<string, unknown> }[],
    failing: null as null | ((path: string, body?: unknown) => Response | null),
    // The message is saved, but its answer never arrives.
    losing: false,
  };
  const app = await openApp(t, {
    installDom: (context) => {
      const dom = installDom(context);
      doc = dom.doc;
      return dom;
    },
    path,
    signedIn,
    workspaces: tenant,
    answer: (to, init) => {
      const url = new URL(to, 'http://localhost');
      const failure = api.failing?.(
        `${init?.method ?? 'GET'} ${to}`,
        init?.body,
      );
      if (failure) return failure;
      if (url.pathname === `/api/public/properties/${propertyId}`)
        return Response.json({
          id: propertyId,
          rentalMode: 'ByRoom',
          name: 'Nhà trọ Hoa Sữa',
          description: 'Mô tả',
          addressLine: '12 Hoa Sữa',
          monthlyRent: null,
          media: [],
          rooms: [],
        });
      if (
        url.pathname === `/api/public/properties/${propertyId}/rooms/${roomId}`
      )
        return Response.json({
          id: roomId,
          roomNumber: '101',
          floor: 1,
          areaM2: 20,
          maxOccupants: 2,
          status: 'Available',
          pricingMode: 'Fixed',
          monthlyRent: 3_450_000,
          priceTiers: [],
          media: [],
        });
      if (init?.method === 'POST') {
        const body = JSON.parse(init.body as string) as Sent & {
          listing?: object;
        };
        api.writes.push({ path: url.pathname, body });
        if (url.pathname.endsWith('/read'))
          return new Response(null, { status: 204 });
        if (url.pathname === '/api/conversations')
          return Response.json(conversation, { status: 201 });
        const saved = api.log.find(({ id }) => id === body.id);
        const sent = saved ?? message(body.id, body.body ?? '', true);
        if (!saved) api.log.push(sent);
        if (api.losing) throw new TypeError('connection lost');
        return Response.json(sent, { status: saved ? 200 : 201 });
      }
      if (url.pathname === '/api/conversations')
        return Response.json({ items: [conversation], nextCursor: null });
      if (url.pathname === `/api/conversations/${conversationId}`)
        return Response.json(conversation);
      if (url.pathname !== `/api/conversations/${conversationId}/messages`)
        return Response.json(
          { code: 'chat_conversation_not_found' },
          { status: 404 },
        );
      const after = url.searchParams.get('after');
      const before = url.searchParams.get('before');
      const end = before ? Number(before) : api.log.length;
      const from = after ? Number(after) : Math.max(0, end - pageSize);
      const to_ = after ? Math.min(end, from + pageSize) : end;
      return Response.json({
        items: api.log.slice(from, to_),
        olderCursor: !after && from > 0 ? String(from) : null,
        latestCursor: before || to_ === 0 ? null : String(to_),
        hasNewer: Boolean(after) && to_ < end,
      });
    },
  });
  const show = (visibilityState: DocumentVisibilityState) =>
    act(async () => {
      Object.assign(doc, { visibilityState });
      (doc as EventTarget).dispatchEvent(new Event('visibilitychange'));
    });
  const has = (text: string) => app.container.textContent.includes(text);
  return { ...app, api, show, has };
}

const inConversation = `/tin-nhan/${conversationId}`;
const count = (text: string, part: string) => text.split(part).length - 1;

test('the menu leads to the inbox, which shows the last message and unread count', async (t) => {
  const { container, see, has } = await open(t, '/tin-nhan');
  await see(() => has('Trần Thu Hà'), 'the conversation');
  assert.ok(has('Phòng còn trống nhé'));
  assert.ok(has('2 tin chưa đọc'));
  const links = container
    .querySelectorAll('a')
    .map((link) => `${link.getAttribute('href')} ${link.textContent}`);
  assert.ok(links.includes('/tin-nhan Tin nhắn'));
  assert.ok(links.includes(`${inConversation} Trần Thu Hà`));
});

test('a conversation shows plain text, marks it read and reads only what is new', async (t) => {
  const { api, container, server, see, show, has } = await open(
    t,
    inConversation,
    [message('m1', '<b>Chào bạn</b>')],
  );
  await see(() => api.writes.length === 1, 'the read mark');
  assert.ok(has('<b>Chào bạn</b>'));
  assert.equal(container.querySelectorAll('b').length, 0);
  assert.deepEqual(api.writes[0], {
    path: `/api/conversations/${conversationId}/read`,
    body: { messageId: 'm1' },
  });

  await show('hidden');
  api.log.push(message('m2', 'Bạn xem phòng lúc nào?'));
  const { length } = server.sent;
  await show('visible');
  await see(() => api.writes.length === 2, 'the second read mark');
  assert.equal(api.writes[1]!.body.messageId, 'm2');
  assert.deepEqual(
    server.sent.slice(length).filter((item) => item.startsWith('GET ')),
    [`GET /api/conversations/${conversationId}/messages?after=1`],
  );
  // Once in the list and once for screen readers.
  assert.equal(count(container.textContent, 'Bạn xem phòng lúc nào?'), 2);
});

test('a read mark that failed is sent again with the next read', async (t) => {
  const app = await open(t, inConversation, [message('m1', 'Chào')]);
  const { api, see, show } = app;
  await see(() => api.writes.length === 1, 'the read mark');
  api.failing = (to) =>
    to.endsWith('/read') ? new Response(null, { status: 500 }) : null;
  api.log.push(message('m2', 'Còn phòng'));
  await show('visible');
  await app.settle();
  assert.equal(api.writes.length, 1);
  api.failing = null;
  await show('visible');
  await see(() => api.writes.length === 2, 'the retry');
  assert.equal(api.writes[1]!.body.messageId, 'm2');
});

test('older messages load above and the whole gap loads below', async (t) => {
  const log = ['a1', 'a2', 'a3', 'a4', 'a5'].map((id) => message(id, id));
  const { api, container, see, show, has } = await open(
    t,
    inConversation,
    log,
    { pageSize: 2 },
  );
  await see(() => has('a5'), 'the newest page');
  assert.ok(!has('a3'));
  await press(container, 'Xem tin cũ hơn');
  await see(() => has('a2'), 'the older page');
  for (const id of ['b1', 'b2', 'b3', 'b4', 'b5'])
    api.log.push(message(id, id));
  await show('visible');
  await see(() => has('b5'), 'every new message');
  const order = container
    .querySelectorAll('li')
    .map((item) => item.textContent.slice(-2));
  assert.deepEqual(order.join(' '), 'a2 a3 a4 a5 b1 b2 b3 b4 b5');
});

test('an unclear send keeps the text, and sending again uses the same id', async (t) => {
  const { api, container, see, has } = await open(t, inConversation);
  await see(() => has('Hãy gửi lời chào'), 'the empty conversation');
  api.failing = (to) => {
    if (to.endsWith('/messages') && to.startsWith('POST'))
      throw new TypeError('connection lost');
    return null;
  };
  await change(container, 'chat-message', 'Phòng còn không?');
  await press(container, 'Gửi tin nhắn');
  await see(() => has('Chưa rõ tin đã tới chưa'), 'the unclear result');
  assert.equal(valueOf(container, 'chat-message'), 'Phòng còn không?');

  // This time the message is saved and only the list is out of reach.
  api.losing = true;
  api.failing = (to) => {
    if (to.startsWith('GET')) throw new TypeError('connection lost');
    return null;
  };
  await press(container, 'Gửi tin nhắn');
  await see(() => api.writes.length === 1, 'the second send');
  assert.equal(valueOf(container, 'chat-message'), 'Phòng còn không?');

  api.losing = false;
  api.failing = null;
  await press(container, 'Gửi tin nhắn');
  await see(() => valueOf(container, 'chat-message') === '', 'the sent text');
  assert.equal(api.writes.length, 2);
  assert.equal(api.writes[0]!.body.id, api.writes[1]!.body.id);
  assert.equal(api.log.length, 1);
  assert.equal(count(container.textContent, 'Phòng còn không?'), 1);
});

test('a busy conversation keeps the text and the id, and its read mark waits', async (t) => {
  const app = await open(t, inConversation, [message('m1', 'Chào')]);
  const { api, container, see, show, has } = app;
  await see(() => api.writes.length === 1, 'the read mark');
  const refused: { path: string; id?: string }[] = [];
  api.failing = (to, body) => {
    if (!to.startsWith('POST')) return null;
    refused.push({ path: to, ...(JSON.parse(body as string) as object) });
    return Response.json(
      { code: 'chat_busy' },
      { status: 503, headers: { 'Retry-After': '1' } },
    );
  };
  api.log.push(message('m2', 'Còn phòng'));
  await show('visible');
  await see(
    () => refused.some(({ path }) => path.endsWith('/read')),
    'the refused read mark',
  );
  assert.ok(!has('đang bận'));

  await change(container, 'chat-message', 'Phòng còn không?');
  await press(container, 'Gửi tin nhắn');
  await see(() => has('Cuộc trò chuyện đang bận'), 'the reason');
  assert.equal(valueOf(container, 'chat-message'), 'Phòng còn không?');

  api.failing = null;
  await press(container, 'Gửi tin nhắn');
  await see(() => valueOf(container, 'chat-message') === '', 'the sent text');
  await see(
    () => api.writes.some(({ body }) => body.messageId === 'm2'),
    'the read mark of the next read',
  );
  const first = refused.find(({ path }) => path.endsWith('/messages'));
  const saved = api.writes.find(({ path }) => path.endsWith('/messages'));
  assert.equal(saved!.body.id, first!.id);
});

test('a message whose answer was lost shows once and leaves the form', async (t) => {
  const { api, container, see, has } = await open(t, inConversation);
  await see(() => has('Hãy gửi lời chào'), 'the empty conversation');
  api.losing = true;
  await change(container, 'chat-message', 'Phòng còn không?');
  await press(container, 'Gửi tin nhắn');
  await see(() => valueOf(container, 'chat-message') === '', 'the sent text');
  assert.ok(!has('Chưa rõ tin đã tới chưa'));
  assert.equal(api.log.length, 1);
  assert.equal(count(container.textContent, 'Phòng còn không?'), 1);
});

test('an empty message is not sent', async (t) => {
  const { api, container, see, has } = await open(t, inConversation);
  await see(() => has('Hãy gửi lời chào'), 'the empty conversation');
  await change(container, 'chat-message', '  \n ');
  await press(container, 'Gửi tin nhắn');
  assert.ok(has('Hãy nhập nội dung tin nhắn.'));
  assert.equal(api.writes.length, 0);
});

for (const [path, shown] of [
  [inConversation, 'Chào bạn'],
  ['/tin-nhan', 'Phòng còn trống nhé'],
] as const)
  test(`messages leave the page when the server refuses them: ${path}`, async (t) => {
    const { api, see, settle, show, has } = await open(t, path, [
      message('m1', 'Chào bạn'),
    ]);
    await see(() => has(shown), 'the messages');
    api.failing = () => new Response(null, { status: 503 });
    await show('visible');
    await settle();
    // A server failure passes, so the messages stay.
    assert.ok(has(shown));
    api.failing = () => new Response(null, { status: 403 });
    await show('visible');
    await see(() => !has(shown), 'the empty page');
    assert.ok(!has('Trần Thu Hà'));
    api.failing = null;
    await show('visible');
    // All of it is read again, not only what came later.
    await see(() => has(shown), 'the messages again');
  });

test('a place that is no longer public shows no link and no details', async (t) => {
  const hidden = { ...message('m1', 'Chỗ này'), listing: { available: false } };
  const shown = {
    ...message('m2', 'Chỗ kia'),
    listing: {
      available: true,
      propertyId,
      roomId,
      propertyName: 'Nhà trọ Hoa Sữa',
      roomNumber: '101',
      monthlyRent: 3_450_000,
      rentIsFrom: false,
    },
  };
  const { container, see, has } = await open(t, inConversation, [
    hidden,
    shown,
  ]);
  await see(() => has('Chỗ thuê này không còn được công khai.'), 'the card');
  const links = container
    .querySelectorAll('a')
    .filter((link) => link.getAttribute('href')?.startsWith('/tin-dang/'));
  assert.deepEqual(
    links.map((link) => [link.getAttribute('href'), link.textContent]),
    [[`/tin-dang/${propertyId}/phong/${roomId}`, 'Phòng 101, Nhà trọ Hoa Sữa']],
  );
});

test('a conversation of other people shows nothing and is not asked again', async (t) => {
  const other = 'bbbbbbbb-1111-2222-3333-444444444444';
  const { server, see, show, has, settle } = await open(
    t,
    `/tin-nhan/${other}`,
  );
  await see(() => has('Không tìm thấy cuộc trò chuyện'), 'the refusal');
  const { length } = server.sent;
  await show('visible');
  await settle();
  assert.equal(server.sent.length, length);
});

test('a message being written survives a check of the session', async (t) => {
  const app = await open(t, inConversation, [message('m1', 'Chào')]);
  await app.see(() => app.has('Chào'), 'the conversation');
  await change(app.container, 'chat-message', 'Tôi muốn xem phòng');
  const finish = await app.startCheck('rejected');
  await finish();
  assert.equal(valueOf(app.container, 'chat-message'), 'Tôi muốn xem phòng');
});

test('the page of a room opens a conversation only with the first message', async (t) => {
  const { api, container, url, see, has } = await open(
    t,
    `/tin-nhan/moi/${propertyId}/phong/${roomId}`,
  );
  await see(() => has('Phòng 101, Nhà trọ Hoa Sữa'), 'the room');
  assert.equal(api.writes.length, 0);
  await change(container, 'chat-message', 'Phòng còn trống không?');
  await press(container, 'Gửi tin nhắn');
  await see(() => url.pathname === inConversation, 'the conversation');
  const [opened, sent] = api.writes;
  assert.deepEqual(opened, {
    path: '/api/conversations',
    body: { propertyId, roomId },
  });
  assert.equal(sent!.path, `/api/conversations/${conversationId}/messages`);
  assert.equal(sent!.body.body, 'Phòng còn trống không?');
  assert.deepEqual(sent!.body.listing, { propertyId, roomId });
});

test('a landlord is told that the place is their own and keeps the text', async (t) => {
  const { api, container, url, see, has } = await open(
    t,
    `/tin-nhan/moi/${propertyId}`,
  );
  await see(() => has('Nhà trọ Hoa Sữa'), 'the property');
  api.failing = (to) =>
    to === 'POST /api/conversations'
      ? Response.json({ code: 'chat_own_listing' }, { status: 409 })
      : null;
  await change(container, 'chat-message', 'Chào');
  await press(container, 'Gửi tin nhắn');
  await see(() => has('Đây là chỗ cho thuê của bạn'), 'the reason');
  assert.equal(valueOf(container, 'chat-message'), 'Chào');
  assert.equal(url.pathname, `/tin-nhan/moi/${propertyId}`);
});

test('a guest signs in first', async (t) => {
  const { server, url, see } = await open(
    t,
    `/tin-nhan/moi/${propertyId}`,
    [],
    { signedIn: false },
  );
  await see(() => url.pathname === '/dang-nhap', 'the sign-in page');
  assert.ok(!server.sent.some((item) => item.includes('/api/conversations')));
});

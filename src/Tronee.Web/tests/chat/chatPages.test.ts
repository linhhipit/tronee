import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import { act } from 'react';
import { openApp } from '../identity/app.ts';
import {
  change,
  deferred,
  type FakeElement,
  findButton,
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
const rentalRequest = {
  id: 'ffffffff-1111-2222-3333-444444444444',
  status: 'Pending',
  place: {
    propertyId,
    roomId,
    propertyName: 'Nhà trọ Hoa Sữa',
    roomNumber: '101',
    addressLine: '12 Đường Mẫu',
    wardName: 'Xã Mẫu',
    provinceName: 'Tỉnh Mẫu',
  },
  terms: {
    startDate: '2027-01-05',
    endDate: '2027-04-05',
    occupants: 2,
    monthlyRent: 4_000_000,
    depositAmount: 8_000_000,
    paymentDay: 5,
    rulesText: 'Giữ yên tĩnh.',
  },
  rejectedReason: null,
  deposit: null,
  createdAt: '2026-12-24T03:00:00Z',
  updatedAt: '2026-12-24T03:00:00Z',
  canWithdraw: true,
};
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
  options: {
    signedIn?: boolean;
    pageSize?: number;
    inbox?: (typeof conversation)[];
  } = {},
) {
  const { pageSize = 30, signedIn = true } = options;
  let doc: {
    activeElement: FakeElement | null;
    dispatchEvent: (event: Event) => boolean;
    title: string;
  };
  const api = {
    log,
    // The newest activity comes first, two on a page when there are more.
    inbox: options.inbox ?? [conversation],
    writes: [] as { path: string; body: Record<string, unknown> }[],
    failing: null as null | ((path: string, body?: unknown) => Response | null),
    // The message is saved, but its answer never arrives.
    losing: false,
    // Answers wait for this after the server has done its work.
    holding: null as null | ((path: string) => Promise<void> | null),
  };
  const respond = (to: string, init?: RequestInit): Response => {
    const url = new URL(to, 'http://localhost');
    const failure = api.failing?.(`${init?.method ?? 'GET'} ${to}`, init?.body);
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
    if (url.pathname === `/api/public/properties/${propertyId}/rooms/${roomId}`)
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
    if (url.pathname === `/api/rental-requests/${rentalRequest.id}`)
      return Response.json(rentalRequest);
    if (init?.method === 'POST') {
      const body = JSON.parse(init.body as string) as Sent & {
        listing?: object;
      };
      api.writes.push({ path: url.pathname, body });
      if (url.pathname.endsWith('/read'))
        return new Response(null, { status: 204 });
      if (
        url.pathname === '/api/conversations' ||
        url.pathname === '/api/conversations/from-rental-request'
      )
        return Response.json(conversation, { status: 201 });
      const saved = api.log.find(({ id }) => id === body.id);
      const sent = saved ?? message(body.id, body.body ?? '', true);
      if (!saved) api.log.push(sent);
      return Response.json(sent, { status: saved ? 200 : 201 });
    }
    if (url.pathname === '/api/conversations') {
      const cursor = url.searchParams.get('cursor');
      const rest = api.inbox
        .filter(({ activityAt }) => !cursor || activityAt < cursor)
        .sort((a, b) => b.activityAt.localeCompare(a.activityAt));
      const items = rest.slice(0, 2);
      return Response.json({
        items,
        nextCursor: rest.length > 2 ? items.at(-1)!.activityAt : null,
      });
    }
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
  };
  const app = await openApp(t, {
    installDom: (context) => {
      const dom = installDom(context);
      const { container } = dom;
      doc = Object.assign(dom.doc, {
        title: '',
        querySelector: (selector: string) =>
          container.querySelectorAll(selector)[0] ?? null,
      });
      return dom;
    },
    path,
    signedIn,
    workspaces: tenant,
    answer: async (to, init) => {
      const response = respond(to, init);
      await api.holding?.(`${init?.method ?? 'GET'} ${to}`);
      if (api.losing && init?.method === 'POST' && to.endsWith('/messages'))
        throw new TypeError('connection lost');
      return response;
    },
  });
  const show = (visibilityState: DocumentVisibilityState) =>
    act(async () => {
      Object.assign(doc, { visibilityState });
      doc.dispatchEvent(new Event('visibilitychange'));
    });
  const has = (text: string) => app.container.textContent.includes(text);
  const focused = () => doc.activeElement;
  const title = () => doc.title;
  // The keyboard reaches a button and presses it.
  const pressFocused = async (label: string) => {
    const button = findButton(app.container, label);
    button?.focus();
    await press(app.container, label);
    return button;
  };
  // The fake page has no layout, so the test says how far the list is scrolled.
  const scroll = async (scrollTop: number) => {
    const list = app.container
      .querySelectorAll('div')
      .find((item) => item.className === 'chat-log');
    assert.ok(list, 'the list of messages');
    Object.assign(list, { scrollHeight: 1000, clientHeight: 300, scrollTop });
    await act(async () => {
      list.dispatchEvent(new Event('scroll'));
    });
    return list as FakeElement & { scrollTop: number };
  };
  return { ...app, api, show, has, title, focused, pressFocused, scroll };
}

const inConversation = `/tin-nhan/${conversationId}`;
const texts = (container: FakeElement, tag: string) =>
  container.querySelectorAll(tag).map((item) => item.textContent);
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

const inboxOf = (names: string) =>
  [...names].map((title, index) => ({
    ...conversation,
    id: title,
    title,
    activityAt: `2026-12-24T03:0${9 - index}:00Z`,
  }));
const titles = (container: FakeElement) =>
  container
    .querySelectorAll('ul')
    .find(({ className }) => className === 'chat-inbox')
    ?.querySelectorAll('a')
    .map(({ textContent }) => textContent)
    .join('');

const more = 'Xem cuộc trò chuyện cũ hơn';

test('the inbox loads page after page and keeps the focus in place', async (t) => {
  const app = await open(t, '/tin-nhan', [], { inbox: inboxOf('ABCDE') });
  const { api, container, server, see, show, has, focused, pressFocused } = app;
  await see(() => titles(container) === 'AB', 'the first page');
  const button = await pressFocused(more);
  await see(() => titles(container) === 'ABCD', 'the second page');
  assert.ok(focused() === button);

  api.failing = () => new Response(null, { status: 503 });
  await press(container, more);
  await see(() => has('Chưa tải thêm được'), 'the failure');
  assert.ok(focused() === button);
  api.failing = null;
  await press(container, more);
  await see(() => titles(container) === 'ABCDE', 'the last page');
  assert.ok(!has('Chưa tải thêm được'));
  assert.equal(findButton(container, more), null);
  // The next Tab goes to the first conversation that is new.
  assert.equal(focused()?.textContent, 'D');
  const asked = server.sent.filter((item) => item.includes('cursor='));
  assert.equal(asked.length, 3);

  api.failing = () => new Response(null, { status: 503 });
  await show('visible');
  await see(() => has('Chưa cập nhật được'), 'the lost connection');
  api.failing = null;
  await pressFocused('Thử lại');
  await see(() => !has('Chưa cập nhật được'), 'the connection');
  assert.equal(focused()?.tagName, 'MAIN');
  assert.equal(titles(container), 'ABCDE');
});

test('a late page of the inbox leaves a conversation that moved up on top', async (t) => {
  const app = await open(t, '/tin-nhan', [], { inbox: inboxOf('ABC') });
  const { api, container, see, settle, show, has } = app;
  await see(() => titles(container) === 'AB', 'the first page');
  const buttons = container.querySelectorAll('button').length;
  const answer = deferred<void>();
  api.holding = (to) => (to.includes('cursor=') ? answer.promise : null);
  await press(container, more);
  api.inbox = api.inbox.map((item) =>
    item.id === 'C'
      ? { ...item, unreadCount: 7, activityAt: '2026-12-24T04:00:00Z' }
      : item,
  );
  await show('visible');
  await see(() => titles(container) === 'CAB', 'the refresh');
  await act(async () => answer.resolve());
  await settle();
  assert.equal(container.querySelectorAll('button').length, buttons - 1);
  assert.equal(titles(container), 'CAB');
  assert.ok(has('7 tin chưa đọc'));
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

test('new messages are marked read only once somebody reads the end', async (t) => {
  const app = await open(t, inConversation, [message('m1', 'Chào')]);
  const { api, see, settle, show, has, scroll } = app;
  const marks = () => api.writes.map(({ body }) => body.messageId).join(' ');
  await see(() => marks() === 'm1', 'the first read mark');

  const list = await scroll(100);
  api.log.push(message('m2', 'Còn phòng'), message('m3', 'Mời bạn xem'));
  await show('visible');
  await see(() => has('Mời bạn xem'), 'the new messages');
  await settle();
  assert.equal(marks(), 'm1');
  assert.equal(list.scrollTop, 100);

  await scroll(300);
  await settle();
  assert.equal(marks(), 'm1');
  await scroll(690);
  await see(() => marks() === 'm1 m3', 'the read mark at the end');
  await scroll(700);
  await show('visible');
  await settle();
  assert.equal(marks(), 'm1 m3');
});

test('a list that grows to show its end is read without a scroll', async (t) => {
  const app = await open(t, inConversation, [message('m1', 'Chào')]);
  const { api, see, settle, show, has, scroll } = app;
  const marks = () => api.writes.map(({ body }) => body.messageId).join(' ');
  await see(() => marks() === 'm1', 'the first read mark');
  const list = await scroll(100);
  api.log.push(message('m2', 'Còn phòng'));
  await show('visible');
  await see(() => has('Còn phòng'), 'the new message');
  await settle();
  assert.equal(marks(), 'm1');

  // A larger window or a turned phone changes the size and sends no scroll event.
  Object.assign(list, { clientHeight: 1000, scrollTop: 0 });
  await show('visible');
  await see(() => marks() === 'm1 m2', 'the read mark after the resize');
  api.log.push(message('m3', 'Mời bạn xem'));
  await show('visible');
  await see(() => marks() === 'm1 m2 m3', 'the next read mark');
  assert.equal(list.scrollTop, 1000);
});

test('a list that shrinks at its end still follows new messages', async (t) => {
  const app = await open(t, inConversation, [message('m1', 'Chào')]);
  const { api, see, show, scroll } = app;
  const marks = () => api.writes.map(({ body }) => body.messageId).join(' ');
  await see(() => marks() === 'm1', 'the first read mark');
  const list = await scroll(700);
  // The keyboard of a phone covers a part of the list.
  Object.assign(list, { clientHeight: 100 });
  api.log.push(message('m2', 'Còn phòng'));
  await show('visible');
  await see(() => marks() === 'm1 m2', 'the read mark of the new message');
  assert.equal(list.scrollTop, 1000);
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

test('a message seen before its send fails is sent, without an error', async (t) => {
  const app = await open(t, inConversation, [message('m1', 'Chào')]);
  const { api, container, see, settle, show, has, scroll } = app;
  const marks = () => api.writes.filter(({ path }) => path.endsWith('/read'));
  await see(() => marks().length === 1, 'the conversation');
  const list = await scroll(100);
  const answer = deferred<void>();
  api.losing = true;
  api.holding = (to) =>
    to.startsWith('POST') && to.endsWith('/messages') ? answer.promise : null;
  await change(container, 'chat-message', 'Phòng còn không?');
  await press(container, 'Gửi tin nhắn');
  api.log.push(message('m2', 'Còn nhé'));
  await show('visible');
  await see(() => has('Còn nhé'), 'the message and its reply in the list');
  await settle();
  assert.equal(list.scrollTop, 100);
  assert.equal(marks().length, 1);
  await act(async () => answer.resolve());
  await see(() => has('Đã gửi tin nhắn.'), 'the result');
  assert.ok(!has('Chưa rõ tin đã tới chưa'));
  assert.equal(valueOf(container, 'chat-message'), '');
  // Whoever sends goes to the end of the list, so the reply is read too.
  assert.equal(list.scrollTop, 1000);
  await see(() => marks().at(-1)?.body.messageId === 'm2', 'the read mark');

  // The same words again are a new message now.
  api.losing = false;
  await change(container, 'chat-message', 'Phòng còn không?');
  await press(container, 'Gửi tin nhắn');
  await see(() => texts(container, 'li').length === 4, 'the second message');
  assert.equal(new Set(api.log.map(({ id }) => id)).size, 4);
});

test('a late answer to a send keeps the message above its reply', async (t) => {
  const app = await open(t, inConversation, [message('m1', 'Chào')]);
  const { api, container, see, show, has, scroll } = app;
  await see(() => has('Chào'), 'the conversation');
  const list = await scroll(100);
  const answer = deferred<void>();
  api.holding = (to) =>
    to.startsWith('POST') && to.endsWith('/messages') ? answer.promise : null;
  await change(container, 'chat-message', 'Phòng còn không?');
  await press(container, 'Gửi tin nhắn');
  api.log.push(message('m2', 'Còn nhé'));
  await show('visible');
  await see(() => has('Còn nhé'), 'the reply');
  // Later reads bring nothing, so they cannot repair the order.
  await act(async () => answer.resolve());
  await see(() => has('Đã gửi tin nhắn.'), 'the result');
  const bodies = container
    .querySelectorAll('p')
    .filter(({ className }) => className === 'chat-body')
    .map(({ textContent }) => textContent);
  assert.deepEqual(bodies, ['Chào', 'Phòng còn không?', 'Còn nhé']);
  // Whoever sends goes to the end of the list.
  assert.equal(list.scrollTop, 1000);
});

test('the focus stays on the page when a used button goes away', async (t) => {
  const log = ['a1', 'a2', 'a3', 'a4', 'a5'].map((id) => message(id, id));
  const app = await open(t, inConversation, log, { pageSize: 2 });
  const { api, container, see, show, has, focused, pressFocused } = app;
  await see(() => has('a5'), 'the newest page');
  const older = await pressFocused('Xem tin cũ hơn');
  await see(() => has('a2'), 'the older page');
  assert.ok(focused() === older);
  await press(container, 'Xem tin cũ hơn');
  await see(() => has('a1'), 'the oldest page');
  assert.equal(findButton(container, 'Xem tin cũ hơn'), null);
  assert.equal(focused()?.className, 'chat-log');

  api.failing = () => new Response(null, { status: 503 });
  await show('visible');
  await see(() => has('Mất kết nối'), 'the lost connection');
  const retry = await pressFocused('Thử lại');
  assert.ok(focused() === retry);
  api.failing = null;
  await press(container, 'Thử lại');
  await see(() => !has('Mất kết nối'), 'the connection');
  assert.equal(focused()?.tagName, 'MAIN');

  // Nobody is taken away from the text that they are writing.
  const field = container.querySelectorAll('textarea')[0]!;
  api.failing = () => new Response(null, { status: 503 });
  await show('visible');
  await see(() => has('Mất kết nối'), 'the lost connection');
  field.focus();
  api.failing = null;
  await show('visible');
  await see(() => !has('Mất kết nối'), 'the connection');
  assert.ok(focused() === field);
});

test('a conversation that is gone after a retry keeps the focus on the page', async (t) => {
  const app = await open(t, inConversation, [message('m1', 'Chào')]);
  const { api, see, show, has, title, focused, pressFocused } = app;
  await see(() => has('Chào'), 'the conversation');
  api.failing = () => new Response(null, { status: 503 });
  await show('visible');
  await see(() => has('Mất kết nối'), 'the lost connection');
  api.failing = () =>
    Response.json({ code: 'chat_conversation_not_found' }, { status: 404 });
  await pressFocused('Thử lại');
  await see(() => has('Không tìm thấy cuộc trò chuyện'), 'the refusal');
  assert.equal(focused()?.tagName, 'MAIN');
  assert.equal(title(), 'Không tìm thấy cuộc trò chuyện, Tronee');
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
    const { api, see, settle, show, has, title } = await open(t, path, [
      message('m1', 'Chào bạn'),
    ]);
    await see(() => has(shown), 'the messages');
    const named = path === inConversation;
    assert.equal(title().includes('Trần Thu Hà'), named);
    api.failing = () => new Response(null, { status: 503 });
    await show('visible');
    await settle();
    // A server failure passes, so the messages stay.
    assert.ok(has(shown));
    assert.ok(!has('không có quyền'));
    api.failing = () => new Response(null, { status: 403 });
    await show('visible');
    await see(() => !has(shown), 'the empty page');
    assert.ok(!has('Trần Thu Hà'));
    assert.ok(!title().includes('Trần Thu Hà'), title());
    assert.ok(has('Bạn không có quyền xem'));
    assert.ok(!has('kết nối'));
    api.failing = null;
    await show('visible');
    // All of it is read again, not only what came later.
    await see(() => has(shown), 'the messages again');
    assert.equal(title().includes('Trần Thu Hà'), named);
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

test('a first message with an unclear result is sent again with the same id', async (t) => {
  const { api, container, url, see, has } = await open(
    t,
    `/tin-nhan/moi/${propertyId}/phong/${roomId}`,
  );
  await see(() => has('Phòng 101, Nhà trọ Hoa Sữa'), 'the room');
  await change(container, 'chat-message', 'Phòng còn trống không?');
  api.losing = true;
  await press(container, 'Gửi tin nhắn');
  await see(() => has('Chưa rõ tin đã tới chưa'), 'the unclear result');
  assert.equal(valueOf(container, 'chat-message'), 'Phòng còn trống không?');
  assert.ok(url.pathname.startsWith('/tin-nhan/moi/'));

  api.losing = false;
  await press(container, 'Gửi tin nhắn');
  await see(() => url.pathname === inConversation, 'the conversation');
  const sends = api.writes.filter(({ path }) => path.endsWith('/messages'));
  assert.equal(sends.length, 2);
  assert.deepEqual(sends[0], sends[1]);
  assert.equal(api.log.length, 1);
  await see(() => texts(container, 'li').length === 1, 'the message once');
});

test('closing the form keeps the text and the id of an unclear send', async (t) => {
  const { api, container, url, see, has, focused } = await open(
    t,
    `/yeu-cau-thue/${rentalRequest.id}`,
  );
  const action = 'Nhắn chủ trọ';
  await see(() => findButton(container, action) !== null, 'the request');
  await press(container, action);
  api.losing = true;
  await change(container, 'chat-message', 'Tôi muốn xem phòng');
  await press(container, 'Gửi tin nhắn');
  await see(() => has('Chưa rõ tin đã tới chưa'), 'the unclear result');
  await press(container, 'Đóng');
  assert.equal(container.querySelectorAll('textarea').length, 0);
  assert.equal(focused()?.textContent, action);

  api.losing = false;
  await press(container, action);
  assert.equal(valueOf(container, 'chat-message'), 'Tôi muốn xem phòng');
  // The reason to send the same words again is still there.
  assert.ok(has('Chưa rõ tin đã tới chưa'));
  await change(container, 'chat-message', 'Tôi muốn xem phòng');
  await press(container, 'Gửi tin nhắn');
  await see(() => url.pathname === inConversation, 'the conversation');
  const sends = api.writes.filter(({ path }) => path.endsWith('/messages'));
  assert.equal(sends.length, 2);
  assert.equal(sends[0]!.body.id, sends[1]!.body.id);
  assert.equal(api.log.length, 1);
});

test('a conversation that comes back after a refusal opens at its end', async (t) => {
  const app = await open(t, inConversation, [message('m1', 'Chào bạn')]);
  const { api, see, show, has, scroll } = app;
  const marks = () => api.writes.map(({ body }) => body.messageId).join(' ');
  await see(() => marks() === 'm1', 'the read mark');
  await scroll(100);
  api.failing = () => new Response(null, { status: 403 });
  await show('visible');
  await see(() => !has('Chào bạn'), 'the empty page');
  api.failing = null;
  api.log.push(message('m2', 'Còn phòng'));
  await show('visible');
  await see(() => marks() === 'm1 m2', 'the read mark of the new list');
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

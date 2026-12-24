import assert from 'node:assert/strict';
import { test } from 'node:test';
import { act, createElement, type ReactNode } from 'react';
import { createRoot } from 'react-dom/client';
import { MemoryRouter, Route, Routes } from 'react-router';
import type { AccountRequest } from '../../src/features/identity/accountRequest.ts';
import { setRoomPublication } from '../../src/features/properties/roomApi.ts';
import {
  change,
  deferred,
  findButton,
  flushUi,
  installDom,
  loadUi,
  mount,
  press,
  propertyId,
  roomId,
  signedInSession,
} from './support.ts';

// support.ts registers the TSX loader, so the pages load after it.
async function loadRoomUi() {
  const { AccountSessionScope } = await loadUi();
  const page =
    await import('../../src/features/properties/RoomManagementPage.tsx');
  const list = await import('../../src/features/properties/PropertyRooms.tsx');
  return {
    AccountSessionScope,
    RoomManagementPage: page.RoomManagementPage as unknown as () => ReactNode,
    PropertyRooms: list.PropertyRooms as unknown as (props: {
      request: AccountRequest;
      propertyId: string;
    }) => ReactNode,
  };
}

const room = {
  id: roomId,
  rentalPropertyId: propertyId,
  roomNumber: 'P101',
  floor: 1,
  areaM2: 20,
  maxOccupants: 2,
  status: 'Available',
  isPublished: false,
  pricingMode: 'Fixed',
  monthlyRent: 3_450_000,
  priceTiers: [],
};

test('RoomManagementPage: displays missing publication conditions from API errors and prevents duplicate publish click', async (t) => {
  const { container } = installDom(t);
  const { RoomManagementPage, AccountSessionScope } = await loadRoomUi();
  let publishCalls = 0;
  const gate = deferred<Response>();

  const { session } = await signedInSession(async (path, init) => {
    if (path === `/api/properties/${propertyId}/rooms/${roomId}`) {
      return Response.json({
        id: roomId,
        rentalPropertyId: propertyId,
        roomNumber: 'P101',
        floor: 1,
        areaM2: 20,
        maxOccupants: 2,
        status: 'Available',
        isPublished: false,
        pricingMode: 'Fixed',
        monthlyRent: null,
        priceTiers: [],
      });
    }
    if (path === `/api/properties/${propertyId}/rooms/${roomId}/media`) {
      return Response.json({ coverMediaId: null, items: [] });
    }
    if (
      path === `/api/properties/${propertyId}/rooms/${roomId}/publication` &&
      init?.method === 'POST'
    ) {
      publishCalls++;
      return await gate.promise;
    }
    return new Response(null, { status: 404 });
  });

  const root = createRoot(container as unknown as HTMLElement);
  try {
    await act(async () => {
      root.render(
        createElement(
          AccountSessionScope,
          { session },
          createElement(
            MemoryRouter,
            { initialEntries: [`/tai-san/${propertyId}/phong/${roomId}`] },
            createElement(
              Routes,
              null,
              createElement(Route, {
                path: '/tai-san/:propertyId/phong/:roomId',
                element: createElement(RoomManagementPage),
              }),
            ),
          ),
        ),
      );
    });
    await flushUi();

    const pubBtn = findButton(container, 'Công khai phòng');
    assert.ok(pubBtn, 'Publish room button must render');

    await act(async () => {
      pubBtn.click();
      pubBtn.click();
    });
    await flushUi();
    assert.equal(publishCalls, 1, 'Duplicate publish click must be ignored');

    await act(async () => {
      gate.resolve(
        Response.json(
          {
            code: 'room_cover_required',
            title: 'Vui lòng thêm ảnh bìa cho phòng trước khi công khai.',
          },
          { status: 409 },
        ),
      );
    });
    await flushUi();

    assert.ok(container.textContent.includes('ảnh bìa'));
  } finally {
    await act(async () => {
      root.unmount();
    });
    session.dispose();
  }
});

test('setRoomPublication: returns updated publication status on 200', async () => {
  const { session, request } = await signedInSession((path, init) => {
    if (
      path === `/api/properties/${propertyId}/rooms/${roomId}/publication` &&
      init?.method === 'POST'
    ) {
      return Response.json({
        id: roomId,
        rentalPropertyId: propertyId,
        status: 'Available',
        isPublished: true,
        updatedAt: '2026-12-23T14:00:00Z',
      });
    }
    return new Response(null, { status: 404 });
  });
  try {
    const res = await setRoomPublication(request, propertyId, roomId, true);
    assert.equal(res.isPublished, true);
    assert.equal(res.status, 'Available');
  } finally {
    session.dispose();
  }
});

const roomPath = `/tai-san/${propertyId}/phong/${roomId}`;
const roomRoute = '/tai-san/:propertyId/phong/:roomId';

test('RoomManagementPage: the price form keeps the saved pricing mode while the draft mode is edited', async (t) => {
  const { RoomManagementPage } = await loadRoomUi();
  const sent: unknown[] = [];
  const { container } = await mount(
    t,
    roomPath,
    roomRoute,
    createElement(RoomManagementPage),
    (path, init) => {
      if (init?.method === 'POST') {
        sent.push(JSON.parse(String(init.body)));
        return Response.json(room);
      }
      return Response.json(
        path.endsWith('/media') ? { coverMediaId: null, items: [] } : room,
      );
    },
  );
  await change(container, 'room-pricing-mode', 'ByOccupancy');
  await press(container, 'Lưu giá phòng');
  assert.deepEqual(sent, [{ monthlyRent: 3_450_000, priceTiers: [] }]);
});

test('RoomManagementPage: an area with three decimals is not sent', async (t) => {
  const { RoomManagementPage } = await loadRoomUi();
  let posts = 0;
  const { container } = await mount(
    t,
    `/tai-san/${propertyId}/phong/tao`,
    '/tai-san/:propertyId/phong/tao',
    createElement(RoomManagementPage),
    () => {
      posts++;
      return Response.json({ code: 'room_duplicate_number' }, { status: 409 });
    },
  );
  await change(container, 'room-number', 'P101');
  await change(container, 'room-area', '20.125');
  await press(container, 'Tạo phòng nháp');
  assert.equal(posts, 0);
  assert.match(container.textContent, /tối đa 2 chữ số thập phân/);
  await change(container, 'room-area', '20.5');
  await press(container, 'Tạo phòng nháp');
  assert.equal(posts, 1);
  assert.match(container.textContent, /Số phòng đã tồn tại/);
});

test('PropertyRooms: lists hidden and public rooms, then shows empty, malformed and retry', async (t) => {
  const { PropertyRooms } = await loadRoomUi();
  const answers: unknown[] = [
    [{ ...room, floor: '1' }],
    [room, { ...room, id: 'r2', roomNumber: 'P102', isPublished: true }],
  ];
  const { container } = await mount(
    t,
    '/x',
    '/x',
    (request) => createElement(PropertyRooms, { request, propertyId }),
    () => Response.json(answers.shift()),
  );
  assert.match(container.textContent, /không đúng định dạng/);
  await press(container, 'Tải lại danh sách phòng');
  assert.match(container.textContent, /Phòng P101Đang ẩn3\.450\.000 ₫/);
  assert.match(container.textContent, /Phòng P102Đang công khai/);
});

test('PropertyRooms: explains an empty list', async (t) => {
  const { PropertyRooms } = await loadRoomUi();
  const { container } = await mount(
    t,
    '/x',
    '/x',
    (request) => createElement(PropertyRooms, { request, propertyId }),
    () => Response.json([]),
  );
  assert.match(container.textContent, /Chưa có phòng nào/);
});

const publishLabel = 'Công khai phòng';
const hideLabel = 'Gỡ công khai phòng';

// Opens a room whose publication the server changes, or not, on a write.
async function openPublication(
  t: Parameters<typeof mount>[0],
  before: boolean,
  write: (server: { isPublished: boolean }) => Response,
  read: () => Response | null = () => null,
) {
  const { RoomManagementPage } = await loadRoomUi();
  const server = { isPublished: before, reads: 0, writes: 0 };
  const { container } = await mount(
    t,
    roomPath,
    roomRoute,
    createElement(RoomManagementPage),
    (path, init) => {
      if (init?.method && init.method !== 'GET') {
        server.writes++;
        return write(server);
      }
      if (path.endsWith('/media'))
        return Response.json({ coverMediaId: null, items: [] });
      server.reads++;
      return (
        (server.writes > 0 && read()) ||
        Response.json({ ...room, isPublished: server.isPublished })
      );
    },
  );
  return { container, server };
}

for (const [name, after, button, next, shown] of [
  ['publishing', true, publishLabel, hideLabel, /hiện đang công khai/],
  ['hiding', false, hideLabel, publishLabel, /hiện đang ẩn/],
] as const) {
  test(`RoomManagementPage: ${name} with a lost reply shows the recorded status`, async (t) => {
    const { container, server } = await openPublication(t, !after, (state) => {
      state.isPublished = after;
      throw new TypeError('network');
    });
    await press(container, button);
    assert.equal(server.reads, 2);
    assert.match(container.textContent, shown);
    assert.ok(findButton(container, next));
    assert.ok(!findButton(container, button));
    assert.doesNotMatch(container.textContent, /Không thể kết nối/);
  });

  test(`RoomManagementPage: ${name} done elsewhere shows the recorded status`, async (t) => {
    const { container } = await openPublication(t, !after, (state) => {
      state.isPublished = after;
      return Response.json({ code: 'room_state_conflict' }, { status: 409 });
    });
    await press(container, button);
    assert.match(container.textContent, shown);
    assert.ok(findButton(container, next));
  });

  test(`RoomManagementPage: ${name} that never arrived can be sent again`, async (t) => {
    const { container, server } = await openPublication(t, !after, () => {
      throw new TypeError('network');
    });
    await press(container, button);
    assert.match(container.textContent, /chưa được ghi nhận/);
    await press(container, button);
    assert.equal(server.writes, 2);
  });
}

test('RoomManagementPage: an unknown publication stays unknown until the room can be read', async (t) => {
  let broken = true;
  const { container } = await openPublication(
    t,
    false,
    (state) => {
      state.isPublished = true;
      throw new TypeError('network');
    },
    () => (broken ? new Response(null, { status: 500 }) : null),
  );
  await press(container, publishLabel);
  assert.match(container.textContent, /Chưa rõ yêu cầu/);
  broken = false;
  await press(container, 'Thử lại');
  assert.match(container.textContent, /hiện đang công khai/);
  assert.ok(findButton(container, hideLabel));
});

test('RoomManagementPage: a missing requirement is still shown without another read', async (t) => {
  const { container, server } = await openPublication(t, false, () =>
    Response.json({ code: 'room_cover_required' }, { status: 409 }),
  );
  await press(container, publishLabel);
  assert.match(container.textContent, /ảnh bìa/);
  assert.equal(server.reads, 1);
});

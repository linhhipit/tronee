import assert from 'node:assert/strict';
import { test } from 'node:test';
import { act, createElement, type ReactNode } from 'react';
import { createRoot } from 'react-dom/client';
import { MemoryRouter, Route, Routes } from 'react-router';
import type { AccountRequest } from '../../src/features/identity/accountRequest.ts';
import type { PropertyStatus } from '../../src/features/properties/propertyTypes.ts';
import { setRoomPublication } from '../../src/features/properties/roomApi.ts';
import {
  change,
  chooseFile,
  deferred,
  findButton,
  flushUi,
  imageFile,
  installDom,
  loadUi,
  mount,
  press,
  propertyId,
  roomId,
  signedInSession,
  uploadId,
  valueOf,
} from './support.ts';

// support.ts registers the TSX loader, so the pages load after it.
async function loadRoomUi() {
  const { AccountSessionScope } = await loadUi();
  const page =
    await import('../../src/features/properties/RoomManagementPage.tsx');
  const list = await import('../../src/features/properties/PropertyRooms.tsx');
  const rooms = await import('../../src/features/properties/useOwnedRooms.ts');
  return {
    AccountSessionScope,
    RoomManagementPage: page.RoomManagementPage as unknown as () => ReactNode,
    // The list with the read of the page around it.
    PropertyRooms: (props: {
      request: AccountRequest;
      propertyId: string;
      propertyStatus: PropertyStatus;
    }) =>
      createElement(list.PropertyRooms, {
        owned: rooms.useOwnedRooms(props.request, props.propertyId),
        propertyId: props.propertyId,
        propertyStatus: props.propertyStatus,
      }),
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

const application = (status: string) => ({
  property: {
    id: propertyId,
    name: 'Khu trọ Bình Minh',
    description: 'Gần trường học',
    propertyTypeCode: 'ROOMING_HOUSE',
    addressLine: '45 Lê Lợi',
    wardCode: '00004',
    latitude: 21.03,
    longitude: 105.81,
    status,
    monthlyRent: null,
    rejectedReason: null,
    reviewedAt: null,
    version: 2,
    evidenceId: 'evidence-1',
    submission: 'FirstProperty',
  },
  applicantCapacity: 'Owner',
  provinceCode: '01',
  documents: [],
  screening: 'Checked',
  screeningSimulated: false,
  screeningNotice: null,
});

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

const draftRule =
  'Chỉ có thể sửa thông tin nháp khi phòng còn trống hoặc đã giữ chỗ, và đang ẩn.';

for (const [status, label, editableWhenHidden] of [
  ['Available', /Còn trống/, true],
  ['Reserved', /Đã giữ chỗ/, true],
  ['Occupied', /Đang thuê/, false],
  ['Maintenance', /Đang bảo trì/, false],
] as const)
  for (const isPublished of [false, true]) {
    const editable = editableWhenHidden && !isPublished;
    test(`RoomManagementPage: a ${isPublished ? 'public' : 'hidden'} room that is ${status} ${editable ? 'can' : 'cannot'} be edited`, async (t) => {
      const { RoomManagementPage } = await loadRoomUi();
      const { container } = await mount(
        t,
        roomPath,
        roomRoute,
        createElement(RoomManagementPage),
        (path) =>
          Response.json(
            path.endsWith('/media')
              ? { coverMediaId: null, items: [] }
              : { ...room, status, isPublished },
          ),
      );
      assert.match(container.textContent, label);
      assert.equal(
        Boolean(findButton(container, 'Lưu thông tin nháp')),
        editable,
      );
      assert.equal(container.textContent.includes(draftRule), !editable);
    });
  }

test('RoomManagementPage: a refused draft save names every room that can be edited', async (t) => {
  const { RoomManagementPage } = await loadRoomUi();
  const { container } = await mount(
    t,
    roomPath,
    roomRoute,
    createElement(RoomManagementPage),
    (path, init) =>
      init?.method && init.method !== 'GET'
        ? Response.json({ code: 'room_state_conflict' }, { status: 409 })
        : Response.json(
            path.endsWith('/media')
              ? { coverMediaId: null, items: [] }
              : { ...room, status: 'Reserved' },
          ),
  );
  await press(container, 'Lưu thông tin nháp');
  assert.ok(container.textContent.includes(draftRule));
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
    (request) =>
      createElement(PropertyRooms, {
        request,
        propertyId,
        propertyStatus: 'Published',
      }),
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
    (request) =>
      createElement(PropertyRooms, {
        request,
        propertyId,
        propertyStatus: 'Published',
      }),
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
      if (path === `/api/properties/${propertyId}`)
        return Response.json(application('Published'));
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

type SentRoom = {
  maxOccupants?: number;
  priceTiers: { occupantCount: number; monthlyRent: number }[];
};
const tiersUpTo = (count: number) =>
  Array.from({ length: count }, (_, index) => ({
    occupantCount: index + 1,
    monthlyRent: (index + 1) * 1_000_000,
  }));

// Opens a room priced by its number of people and records what is saved.
async function openTiers(t: Parameters<typeof mount>[0], count: number) {
  const { RoomManagementPage } = await loadRoomUi();
  const sent: SentRoom[] = [];
  let saved = {
    ...room,
    pricingMode: 'ByOccupancy',
    monthlyRent: null,
    maxOccupants: count,
    priceTiers: tiersUpTo(count),
  };
  const { container } = await mount(
    t,
    roomPath,
    roomRoute,
    createElement(RoomManagementPage),
    (path, init) => {
      if (init?.method === 'POST') {
        const body: SentRoom = JSON.parse(String(init.body));
        sent.push(body);
        saved = { ...saved, ...body, monthlyRent: null };
      } else if (path.endsWith('/media'))
        return Response.json({ coverMediaId: null, items: [] });
      else if (path === `/api/properties/${propertyId}`)
        return Response.json(application('Published'));
      return Response.json(saved);
    },
  );
  return { container, sent };
}

for (const button of ['Lưu thông tin nháp', 'Lưu giá phòng'])
  test(`RoomManagementPage: typing another number of people keeps the saved prices in "${button}"`, async (t) => {
    const { container, sent } = await openTiers(t, 4);
    for (const value of ['', '1', '10'])
      await change(container, 'room-max-occ', value);
    await press(container, button);
    assert.deepEqual(sent[0]?.priceTiers, tiersUpTo(4));
  });

test('RoomManagementPage: fewer people drop only the prices above them, when sent', async (t) => {
  const { container, sent } = await openTiers(t, 4);
  await change(container, 'room-max-occ', '2');
  await press(container, 'Lưu giá phòng');
  await press(container, 'Lưu thông tin nháp');
  assert.deepEqual(
    sent.map(({ priceTiers }) => priceTiers.length),
    [4, 2],
  );
  assert.equal(sent[1]?.maxOccupants, 2);
});

for (const button of ['Lưu thông tin nháp', 'Lưu giá phòng'])
  test(`RoomManagementPage: "${button}" keeps every price of a room for 25 people`, async (t) => {
    const { container, sent } = await openTiers(t, 25);
    assert.equal(tierFields(container).length, 25);
    await press(container, button);
    assert.deepEqual(sent[0]?.priceTiers, tiersUpTo(25));
  });

const tierFields = (
  container: Awaited<ReturnType<typeof mount>>['container'],
) =>
  container
    .querySelectorAll('input')
    .filter((item) => item.getAttribute('aria-label')?.startsWith('Bậc giá'));

test('RoomManagementPage: prices that are not drawn are named, sent and can be shown', async (t) => {
  const { container, sent } = await openTiers(t, 130);
  assert.equal(tierFields(container).length, 100);
  assert.match(container.textContent, /Đang hiện 100 trên 130 bậc giá/);
  await press(container, 'Lưu giá phòng');
  assert.deepEqual(sent[0]?.priceTiers, tiersUpTo(130));
  await press(container, 'Hiện thêm bậc giá');
  assert.equal(tierFields(container).length, 130);
  assert.ok(!findButton(container, 'Hiện thêm bậc giá'));
});

for (const [name, property, shown, link] of [
  [
    'public',
    () => Response.json(application('Published')),
    /đang xem được phòng này/,
    true,
  ],
  [
    'hidden',
    () => Response.json(application('Hidden')),
    /Đã bật công khai, nhưng tài sản đang ẩn nên chưa ai/,
    false,
  ],
  [
    'unreadable',
    () => new Response(null, { status: 500 }),
    /chưa rõ người tìm phòng có xem được/,
    false,
  ],
] as const)
  test(`RoomManagementPage: a published room under a property that is ${name}`, async (t) => {
    const { RoomManagementPage } = await loadRoomUi();
    const { container } = await mount(
      t,
      roomPath,
      roomRoute,
      createElement(RoomManagementPage),
      (path) =>
        path === `/api/properties/${propertyId}`
          ? property()
          : Response.json(
              path.endsWith('/media')
                ? { coverMediaId: null, items: [] }
                : { ...room, isPublished: true },
            ),
    );
    assert.match(container.textContent, shown);
    assert.equal(
      container
        .querySelectorAll('a')
        .some((item) => item.getAttribute('href')?.startsWith('/tin-dang/')),
      link,
    );
    assert.equal(/Đang công khai/.test(container.textContent), link);
    assert.ok(findButton(container, hideLabel));
    assert.equal(
      Boolean(findButton(container, 'Đọc lại trạng thái tài sản')),
      name === 'unreadable',
    );
  });

test('PropertyRooms: a published room of a hidden property is not called public', async (t) => {
  const { PropertyRooms } = await loadRoomUi();
  const { container } = await mount(
    t,
    '/x',
    '/x',
    (request) =>
      createElement(PropertyRooms, {
        request,
        propertyId,
        propertyStatus: 'Hidden',
      }),
    () =>
      Response.json([
        room,
        { ...room, id: 'r2', roomNumber: 'P102', isPublished: true },
      ]),
  );
  assert.match(container.textContent, /Phòng P101Đang ẩn/);
  assert.match(
    container.textContent,
    /Phòng P102Đã bật công khai, nhưng tài sản đang ẩn/,
  );
  assert.doesNotMatch(container.textContent, /Đang công khai/);
});

test('RoomManagementPage: a creation with a lost reply leads to the room list first', async (t) => {
  const { RoomManagementPage } = await loadRoomUi();
  let posts = 0;
  const { container } = await mount(
    t,
    `/tai-san/${propertyId}/phong/tao`,
    '/tai-san/:propertyId/phong/tao',
    createElement(RoomManagementPage),
    () => {
      if (posts++ === 0) throw new TypeError('network');
      return Response.json({ code: 'room_duplicate_number' }, { status: 409 });
    },
  );
  const list = () =>
    container
      .querySelectorAll('a')
      .find((item) => item.textContent.startsWith('Xem danh sách phòng'));
  await change(container, 'room-number', 'P101');
  await change(container, 'room-area', '20');
  await press(container, 'Tạo phòng nháp');
  assert.match(container.textContent, /Chưa rõ phòng đã được tạo hay chưa/);
  assert.equal(list()?.getAttribute('href'), `/tai-san/${propertyId}`);
  assert.equal(list()?.getAttribute('target'), '_blank');
  await press(container, 'Tạo phòng nháp');
  assert.match(container.textContent, /có thể do lần gửi trước đã tạo xong/);
  assert.doesNotMatch(container.textContent, /Hãy nhập số phòng khác/);
  assert.ok(list());
  assert.equal(valueOf(container, 'room-number'), 'P101');
});

// Opens a room whose gallery the server keeps.
async function openGallery(
  t: Parameters<typeof mount>[0],
  start: string[],
  loseFirstReply = false,
) {
  const { RoomManagementPage } = await loadRoomUi();
  const server = {
    ids: start,
    cover: start[0] ?? null,
    writes: [] as string[],
  };
  const gallery = () => ({
    coverMediaId: server.cover,
    items: server.ids.map(item),
  });
  const item = (id: string) => ({
    id,
    mediaType: 'Image',
    isCover: id === server.cover,
    url: `/${id}.png`,
  });
  const { container } = await mount(
    t,
    roomPath,
    roomRoute,
    createElement(RoomManagementPage),
    (path, init) => {
      if (path.startsWith('/api/files/'))
        return Response.json(
          {
            uploadId,
            contentType: 'image/png',
            size: 64,
            expiresAt: '2026-12-25T10:00:00Z',
          },
          { status: 201 },
        );
      if (path === `/api/properties/${propertyId}`)
        return Response.json(application('Published'));
      const [, rest] = path.split('/media');
      if (rest === undefined) return Response.json(room);
      if (!init?.method || init.method === 'GET')
        return Response.json(gallery());
      server.writes.push(`${init.method} ${rest}`);
      const id = rest.split('/')[1];
      if (!id) {
        if (server.ids.includes('new'))
          return Response.json(
            { code: 'listing_media_duplicate_object' },
            { status: 409 },
          );
        server.ids = [...server.ids, 'new'];
        server.cover ??= 'new';
        if (loseFirstReply) throw new TypeError('network');
        return Response.json(item('new'), { status: 201 });
      }
      if (init.method === 'DELETE')
        server.ids = server.ids.filter((other) => other !== id);
      else server.cover = id;
      return Response.json(gallery());
    },
  );
  const images = () =>
    container
      .querySelectorAll('img')
      .map((img) => [img.getAttribute('src'), img.getAttribute('alt')]);
  return { container, server, images };
}

test('RoomManagementPage: an image is added, made the cover and another one is deleted', async (t) => {
  const { container, server, images } = await openGallery(t, ['old']);
  await chooseFile(container, 'room-media-upload', imageFile());
  assert.deepEqual(images(), [
    ['/old.png', 'Ảnh bìa phòng P101'],
    ['/new.png', 'Ảnh phòng P101'],
  ]);
  await press(container, 'Đặt làm ảnh bìa');
  assert.deepEqual(images(), [
    ['/old.png', 'Ảnh phòng P101'],
    ['/new.png', 'Ảnh bìa phòng P101'],
  ]);
  await press(container, 'Xóa ảnh');
  assert.deepEqual(images(), [['/new.png', 'Ảnh bìa phòng P101']]);
  assert.deepEqual(server.writes, ['POST ', 'POST /new/cover', 'DELETE /old']);
});

test('RoomManagementPage: an image attached by a request with a lost reply joins the gallery', async (t) => {
  const { container, images } = await openGallery(t, [], true);
  await chooseFile(container, 'room-media-upload', imageFile());
  await press(container, 'Thử gắn lại ảnh vừa tải');
  assert.deepEqual(images(), [['/new.png', 'Ảnh bìa phòng P101']]);
  assert.ok(!findButton(container, 'Thử gắn lại ảnh vừa tải'));
  assert.doesNotMatch(container.textContent, /đã được gắn trước đó/);
});

test('RoomManagementPage: reading the property status again shows progress, a new failure and the result', async (t) => {
  const { RoomManagementPage } = await loadRoomUi();
  const failed = () => new Response(null, { status: 500 });
  let answer: () => Response | Promise<Response> = failed;
  let reads = 0;
  const { container } = await mount(
    t,
    roomPath,
    roomRoute,
    createElement(RoomManagementPage),
    (path) => {
      if (path === `/api/properties/${propertyId}`) {
        reads++;
        return answer();
      }
      return Response.json(
        path.endsWith('/media')
          ? { coverMediaId: null, items: [] }
          : { ...room, isPublished: true },
      );
    },
  );
  const again = 'Đọc lại trạng thái tài sản';
  const reading = 'Đang đọc trạng thái tài sản…';
  const stillFailed = /Vẫn chưa đọc được trạng thái tài sản/;
  assert.doesNotMatch(container.textContent, stillFailed);

  const gate = deferred<Response>();
  answer = () => gate.promise;
  await press(container, again);
  assert.equal(findButton(container, reading)?.disabled, true);
  await press(container, reading);
  assert.equal(reads, 2);
  await act(async () => gate.resolve(failed()));
  await flushUi();
  assert.match(container.textContent, stillFailed);

  answer = () => Response.json(application('Published'));
  await press(container, again);
  assert.match(container.textContent, /đang xem được phòng này/);
  assert.doesNotMatch(container.textContent, stillFailed);
  assert.ok(!findButton(container, again));
});

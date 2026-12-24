import assert from 'node:assert/strict';
import { test, type TestContext } from 'node:test';
import { act, createElement, type ReactNode } from 'react';
import { createRoot } from 'react-dom/client';
import { createMemoryRouter, RouterProvider } from 'react-router';
import {
  findButton,
  installDom,
  loadTsx,
  type FakeElement,
} from '../identity/dom.ts';

const propertyId = 'aaaaaaaa-1111-4111-8111-444444444444';
const roomId = 'bbbbbbbb-1111-4111-8111-444444444444';
const propertyPath = `/tin-dang/${propertyId}`;
const roomPath = `${propertyPath}/phong/${roomId}`;
const propertyUrl = `/api/public/properties/${propertyId}`;
const roomUrl = `${propertyUrl}/rooms/${roomId}`;

const media = (name: string, isCover = false) => ({
  id: `media-${name}`,
  mediaType: 'Image',
  isCover,
  url: `https://media.example.invalid/${name}`,
});

// The fields and their order follow PropertyPublication.cs.
const room = {
  id: roomId,
  roomNumber: '302',
  floor: 3,
  areaM2: 24.5,
  maxOccupants: 2,
  status: 'Available',
  pricingMode: 'ByOccupancy',
  monthlyRent: null,
  priceTiers: [
    { occupantCount: 1, monthlyRent: 3_200_000 },
    { occupantCount: 2, monthlyRent: 3_600_000 },
  ],
  cover: media('room-cover', true),
};
const roomDetail = {
  ...room,
  rentalPropertyId: propertyId,
  media: [media('room-cover', true), media('room-window'), media('room-bath')],
};
const property = {
  id: propertyId,
  propertyTypeCode: 'ROOMING_HOUSE',
  rentalMode: 'ByRoom',
  name: 'Khu trọ Nắng Mai',
  description: 'Gần công viên.\nCó chỗ để xe.',
  rulesText: 'Giữ trật tự sau 22 giờ.',
  addressLine: '123 Đường Hoa Sứ',
  wardCode: '00004',
  wardName: 'Phường Ba Đình',
  provinceCode: '01',
  provinceName: 'Thành phố Hà Nội',
  latitude: 21.03378,
  longitude: 105.81421,
  status: 'Published',
  monthlyRent: null,
  cover: media('property-cover', true),
  media: [media('property-cover', true)],
  rooms: [room],
};

let pages:
  | Promise<{ PropertyPage: () => ReactNode; RoomPage: () => ReactNode }>
  | undefined;
function loadPages() {
  pages ??= (async () => {
    loadTsx();
    const [a, b] = await Promise.all([
      import('../../src/features/listings/PropertyPage.tsx'),
      import('../../src/features/listings/RoomPage.tsx'),
    ]);
    return {
      PropertyPage: a.PropertyPage as () => ReactNode,
      RoomPage: b.RoomPage as () => ReactNode,
    };
  })();
  return pages;
}

type Answers = Record<string, unknown>;

async function open(t: TestContext, path: string, answers: Answers) {
  let unmount = () => {};
  t.after(() => act(async () => unmount()));
  const { doc, container } = installDom(t);
  const { PropertyPage, RoomPage } = await loadPages();
  const sent: { url: string; init: RequestInit }[] = [];
  t.mock.method(
    globalThis,
    'fetch',
    async (url: string, init: RequestInit = {}) => {
      sent.push({ url, init });
      const answer = await answers[url];
      if (answer instanceof Error) throw answer;
      if (answer instanceof Response) return answer.clone();
      return answer === undefined
        ? Response.json({ code: 'property_not_found' }, { status: 404 })
        : Response.json(answer);
    },
  );
  const main = doc.createElement('main');
  container.appendChild(main);
  const router = createMemoryRouter(
    [
      { path: '/', element: 'home' },
      { path: '/tin-dang/:propertyId', element: createElement(PropertyPage) },
      {
        path: '/tin-dang/:propertyId/phong/:roomId',
        element: createElement(RoomPage),
      },
    ],
    { initialEntries: [path] },
  );
  const root = createRoot(main as unknown as HTMLElement);
  unmount = () => root.unmount();
  const settle = () =>
    act(async () => {
      for (let i = 0; i < 5; i++)
        await new Promise((resolve) => setTimeout(resolve, 0));
    });
  await act(async () => {
    root.render(createElement(RouterProvider, { router }));
  });
  await settle();
  return {
    doc,
    main,
    sent,
    settle,
    title: () => (doc as unknown as Document).title,
    text: () => main.textContent,
    // The large image, not a thumbnail.
    photo: () =>
      main
        .querySelectorAll('img')
        .find((image) => image.className === 'listing-photo')
        ?.getAttribute('src') ?? null,
    links: () => main.querySelectorAll('a').map((a) => a.getAttribute('href')),
    async navigate(to: string) {
      await act(async () => router.navigate(to));
      await settle();
    },
    async click(button: FakeElement | null | undefined) {
      assert.ok(button);
      await act(async () => button.click());
      await settle();
    },
    async breakImage(image: FakeElement | undefined) {
      assert.ok(image);
      await act(async () => {
        image.dispatchEvent(new Event('error'));
      });
    },
  };
}

test('a property page shows its public data without any account data', async (t) => {
  const page = await open(t, propertyPath, {
    // A field that the page does not know must stay off the screen.
    [propertyUrl]: { ...property, ownerPhone: '0909999888' },
  });
  for (const expected of [
    'Khu trọ Nắng Mai',
    '123 Đường Hoa Sứ, Phường Ba Đình, Thành phố Hà Nội',
    'Phòng 302',
    '3.200.000 ₫ đến 3.600.000 ₫ mỗi tháng',
    'Giá tùy số người ở',
    '24,5 m², tầng 3, tối đa 2 người',
    'Còn trống',
    'Giữ trật tự sau 22 giờ.',
  ])
    assert.ok(page.text().includes(expected), expected);
  assert.doesNotMatch(page.text(), /0909999888|21[.,]03|105[.,]81|Published/);
  assert.deepEqual(page.links(), [roomPath]);
  assert.equal(page.title(), 'Khu trọ Nắng Mai, Tronee');

  assert.deepEqual(
    page.sent.map(({ url }) => url),
    [propertyUrl],
  );
  const { init } = page.sent[0]!;
  // Cloudflare Access on Development needs its cookie on this request.
  assert.equal(init.credentials, 'same-origin');
  assert.equal(new Headers(init.headers).has('Authorization'), false);
});

test('a room page shows the price for each number of people and the property', async (t) => {
  const page = await open(t, roomPath, {
    [roomUrl]: roomDetail,
    [propertyUrl]: property,
  });
  for (const expected of [
    'Phòng 302',
    '1 người3.200.000 ₫',
    '2 người3.600.000 ₫',
    '123 Đường Hoa Sứ, Phường Ba Đình, Thành phố Hà Nội',
  ])
    assert.ok(page.text().includes(expected), expected);
  assert.deepEqual(page.links(), [propertyPath]);
  assert.equal(page.title(), 'Phòng 302, Tronee');
});

test('no page offers a rental or a deposit', async (t) => {
  for (const [path, change] of [
    [propertyPath, { rentalMode: 'WholeProperty', monthlyRent: 9_000_000 }],
    [roomPath, {}],
  ] as const) {
    await t.test(path, async (st) => {
      const page = await open(st, path, {
        [roomUrl]: roomDetail,
        [propertyUrl]: { ...property, ...change },
      });
      assert.ok(page.text().includes('Chưa thể gửi yêu cầu thuê'));
      const actions = [
        ...page.main.querySelectorAll('button'),
        ...page.main.querySelectorAll('a'),
      ].map((item) => item.getAttribute('aria-label') ?? item.textContent);
      for (const action of actions)
        assert.doesNotMatch(action, /thuê|cọc|liên hệ/i);
      assert.equal(page.main.querySelectorAll('form').length, 0);
    });
  }
});

test('a whole property shows its rent and no list of rooms', async (t) => {
  const page = await open(t, propertyPath, {
    [propertyUrl]: {
      ...property,
      rentalMode: 'WholeProperty',
      monthlyRent: 9_000_000,
      rooms: [],
    },
  });
  assert.ok(page.text().includes('9.000.000 ₫ mỗi tháng'));
  assert.ok(!page.text().includes('Chưa có phòng nào'));
});

test('a listing that was taken down leaves the screen when it is opened again', async (t) => {
  const answers: Answers = { [roomUrl]: roomDetail, [propertyUrl]: property };
  const page = await open(t, propertyPath, answers);
  delete answers[roomUrl];
  await page.navigate(roomPath);
  assert.ok(page.text().includes('Không tìm thấy phòng'));
  assert.deepEqual(page.links(), [propertyPath, '/']);

  delete answers[propertyUrl];
  await page.navigate(propertyPath);
  assert.ok(page.text().includes('Không tìm thấy tài sản'));
  assert.ok(!page.text().includes('Nắng Mai'));
  assert.equal(page.title(), 'Không tìm thấy tài sản, Tronee');
});

test('a room is gone when its property was hidden between the two answers', async (t) => {
  const page = await open(t, roomPath, { [roomUrl]: roomDetail });
  assert.ok(page.text().includes('Không tìm thấy phòng'));
});

test('a room stays readable when only its property fails, and can load it again', async (t) => {
  const answers: Answers = {
    [roomUrl]: roomDetail,
    [propertyUrl]: new Response(null, { status: 503 }),
  };
  const page = await open(t, roomPath, answers);
  assert.ok(page.text().includes('Phòng 302'));
  assert.ok(page.text().includes('Chưa tải được địa chỉ và nội quy.'));
  assert.deepEqual(page.links(), [propertyPath]);
  answers[propertyUrl] = property;
  await page.click(findButton(page.main, 'Tải lại'));
  assert.ok(page.text().includes('123 Đường Hoa Sứ'));
  assert.ok(page.doc.activeElement === page.main);
});

test('an address that is no listing id is not sent to the API', async (t) => {
  for (const path of [
    '/tin-dang/abc',
    '/tin-dang/..%2F..%2Fauth%2Fme',
    `${propertyPath}/phong/%2e%2e`,
  ]) {
    await t.test(path, async (st) => {
      const page = await open(st, path, {});
      assert.ok(page.text().includes('Không tìm thấy'));
      assert.ok(!page.sent.some(({ url }) => url !== propertyUrl));
    });
  }
});

test('a failure can be tried again and says what is wrong', async (t) => {
  for (const [failure, message] of [
    [new TypeError('offline'), 'Hãy kiểm tra kết nối'],
    [new Response(null, { status: 503 }), 'Hãy kiểm tra kết nối'],
    [new Response('<html>'), 'Chưa đọc được thông tin này'],
    [{ ...property, name: 7 }, 'Chưa đọc được thông tin này'],
  ] as const) {
    await t.test(message, async (st) => {
      const answers: Answers = { [propertyUrl]: failure };
      const page = await open(st, propertyPath, answers);
      assert.ok(page.text().includes(message), page.text());
      answers[propertyUrl] = property;
      await page.click(findButton(page.main, 'Thử lại'));
      assert.ok(page.text().includes('Khu trọ Nắng Mai'));
      assert.ok(page.doc.activeElement === page.main);
    });
  }
});

test('an answer for the page before does not replace the page on screen', async (t) => {
  let answer!: (value: unknown) => void;
  const late = new Promise((resolve) => (answer = resolve));
  const page = await open(t, propertyPath, {
    [propertyUrl]: late,
    [roomUrl]: roomDetail,
  });
  await page.navigate('/');
  answer(property);
  await page.settle();
  assert.equal(page.text(), 'home');
  assert.ok(page.sent[0]?.init.signal?.aborted);
});

test('a broken image gives way to the next one, and stays selectable', async (t) => {
  const page = await open(t, roomPath, {
    [roomUrl]: roomDetail,
    [propertyUrl]: property,
  });
  assert.ok(page.photo()?.endsWith('/room-cover'));
  await page.breakImage(page.main.querySelectorAll('img')[0]);
  assert.ok(page.photo()?.endsWith('/room-window'));

  const [cover, , bath] = page.main.querySelectorAll('button');
  assert.equal(cover?.textContent, '1');
  await page.click(cover);
  assert.ok(page.text().includes('Không tải được ảnh.'));
  await page.click(bath);
  assert.ok(page.photo()?.endsWith('/room-bath'));
  assert.equal(bath?.getAttribute('aria-pressed'), 'true');
});

test('missing or unsafe images never hide the text of a listing', async (t) => {
  for (const [name, images, message] of [
    ['none', [], 'Chưa có ảnh.'],
    ['no address', [{ ...media('a'), url: null }], 'Không tải được ảnh.'],
    [
      'unsafe address',
      [{ ...media('a'), url: 'javascript:alert(1)' }],
      'Không tải được ảnh.',
    ],
    ['another type', [{ ...media('a'), mediaType: 'Video' }], 'Chưa có ảnh.'],
  ] as const) {
    await t.test(name, async (st) => {
      const page = await open(st, propertyPath, {
        [propertyUrl]: {
          ...property,
          cover: null,
          media: images,
          rooms: [{ ...room, cover: null }],
        },
      });
      assert.ok(page.text().includes(message), page.text());
      assert.ok(page.text().includes('Khu trọ Nắng Mai'));
      assert.equal(page.main.querySelectorAll('img').length, 0);
    });
  }
});

test('each room status has its own words', async (t) => {
  for (const [status, label] of [
    ['Reserved', 'Đã giữ chỗ'],
    ['Occupied', 'Đang có người thuê'],
    ['Maintenance', 'Đang bảo trì'],
  ] as const) {
    await t.test(status, async (st) => {
      const page = await open(st, propertyPath, {
        [propertyUrl]: { ...property, rooms: [{ ...room, status }] },
      });
      assert.ok(page.text().includes(label));
      assert.ok(!page.text().includes('Còn trống'));
    });
  }
});

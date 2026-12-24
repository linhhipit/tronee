import assert from 'node:assert/strict';
import { test } from 'node:test';
import { openApp } from '../identity/app.ts';
import {
  change,
  installDom,
  landlordWorkspaces,
  press,
  propertyId,
  roomId,
  valueOf,
} from './support.ts';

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

for (const cause of ['expired', 'rejected'] as const) {
  test(`a room being edited survives the renewal of an ${cause} token`, async (t) => {
    const app = await openApp(t, {
      installDom,
      path: `/tai-san/${propertyId}/phong/${roomId}`,
      workspaces: landlordWorkspaces,
      answer: (path) =>
        Response.json(
          path.endsWith('/media') ? { coverMediaId: null, items: [] } : room,
        ),
    });
    const { container, server } = app;
    await app.see(() => valueOf(container, 'room-number') === 'P101', 'room');
    await change(container, 'room-number', 'P205');
    await change(container, 'room-area', '27.5');
    const { length } = server.sent;
    const finish = await app.startCheck(cause);
    const during = cause === 'rejected';
    if (during) await press(container, 'Lưu thông tin nháp');
    await finish();
    assert.deepEqual(server.sent.slice(length), []);
    if (during) assert.match(container.textContent, /Yêu cầu chưa được gửi/);
    assert.equal(valueOf(container, 'room-number'), 'P205');
    assert.equal(valueOf(container, 'room-area'), '27.5');
    await press(container, 'Lưu thông tin nháp');
    assert.equal(
      server.sent.slice(length).filter((item) => !item.startsWith('GET '))
        .length,
      1,
    );
  });
}

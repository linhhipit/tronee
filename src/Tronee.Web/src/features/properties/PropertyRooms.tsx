import { useEffect, useState } from 'react';
import { Link } from 'react-router';
import type { AccountRequest } from '../identity/accountRequest';
import { formatMoneyVnd, propertyErrorMessage } from './propertyApi';
import type { PropertyStatus, RoomDetail } from './propertyTypes';
import {
  listOwnedRooms,
  roomStatusLabels,
  roomVisibility,
  roomVisibilityLabels,
} from './roomApi';

function roomPrice({ pricingMode, monthlyRent, priceTiers }: RoomDetail) {
  if (pricingMode === 'Fixed') {
    return monthlyRent === null
      ? 'Chưa đặt giá'
      : `${formatMoneyVnd(monthlyRent)} / tháng`;
  }
  const lowest = Math.min(...priceTiers.map((tier) => tier.monthlyRent));
  return priceTiers.length === 0
    ? 'Chưa đặt giá'
    : `Từ ${formatMoneyVnd(lowest)} / tháng, theo số người`;
}

export function PropertyRooms({
  request,
  propertyId,
  propertyStatus,
}: {
  readonly request: AccountRequest;
  readonly propertyId: string;
  readonly propertyStatus: PropertyStatus;
}) {
  const [attempt, setAttempt] = useState(0);
  const [rooms, setRooms] = useState<readonly RoomDetail[] | null>(null);
  const [error, setError] = useState<unknown>(null);

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    listOwnedRooms(request, propertyId, signal).then(
      (next) => {
        if (!signal.aborted) setRooms(next);
      },
      (reason: unknown) => {
        if (!signal.aborted) setError(reason);
      },
    );
    return () => controller.abort();
  }, [attempt, propertyId, request]);

  return (
    <div className="prop-card">
      <h2>Phòng</h2>
      {error !== null ? (
        <div role="alert">
          <p>{propertyErrorMessage(error)}</p>
          <button
            type="button"
            className="btn-secondary"
            onClick={() => {
              setError(null);
              setAttempt((value) => value + 1);
            }}
          >
            Tải lại danh sách phòng
          </button>
        </div>
      ) : rooms === null ? (
        <p role="status">Đang tải danh sách phòng…</p>
      ) : rooms.length === 0 ? (
        <p role="status">
          Chưa có phòng nào. Tạo phòng đầu tiên để đặt giá và thêm ảnh.
        </p>
      ) : (
        <ul className="prop-list">
          {rooms.map((room) => (
            <li key={room.id} className="prop-list-item">
              <div className="prop-list-head">
                <Link to={`/tai-san/${propertyId}/phong/${room.id}`}>
                  Phòng {room.roomNumber}
                </Link>
                <span className="prop-chip">
                  {roomVisibilityLabels[roomVisibility(room, propertyStatus)]}
                </span>
              </div>
              <p className="so-tien">{roomPrice(room)}</p>
              <p className="prop-muted">
                Tầng {room.floor}, {room.areaM2} m², tối đa {room.maxOccupants}{' '}
                người, {roomStatusLabels[room.status].toLowerCase()}
              </p>
            </li>
          ))}
        </ul>
      )}
      <div className="prop-actions">
        <Link
          className="btn-secondary prop-link-btn"
          to={`/tai-san/${propertyId}/phong/tao`}
        >
          Tạo phòng mới
        </Link>
      </div>
    </div>
  );
}

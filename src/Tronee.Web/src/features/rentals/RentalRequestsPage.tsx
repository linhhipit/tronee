import { useCallback, useState } from 'react';
import { Link } from 'react-router';
import type { AccountRequest } from '../identity/accountRequest';
import { PropertyAccess } from '../properties/PropertyAccess';
import '../properties/properties.css';
import { LoadFailure } from './RentalParts';
import {
  listRentalRequests,
  rentalStatuses,
  type RentalSide,
  type RentalStatus,
} from './rentalsApi';
import {
  applicantName,
  formatDate,
  formatTime,
  placeName,
  rentalListPaths,
  rentalStatusLabels,
  rentText,
} from './rentalText';
import { useRentalData } from './useRentalData';

const texts = {
  tenant: {
    title: 'Yêu cầu thuê của tôi',
    empty: 'Bạn chưa gửi yêu cầu thuê nào.',
  },
  landlord: {
    title: 'Yêu cầu thuê nhận được',
    empty: 'Chưa có ai gửi yêu cầu thuê.',
  },
} as const;

function RentalRequests({
  side,
  request,
}: {
  readonly side: RentalSide;
  readonly request: AccountRequest;
}) {
  const [status, setStatus] = useState<RentalStatus | ''>('');
  const [offset, setOffset] = useState(0);
  const load = useCallback(
    (signal: AbortSignal) =>
      listRentalRequests(request, side, status, offset, signal),
    [request, side, status, offset],
  );
  const { data: page, error, reload } = useRentalData(load);
  const { title, empty } = texts[side];

  return (
    <section className="prop-page">
      <header className="prop-header">
        <h1>{title}</h1>
      </header>
      <div className="prop-form">
        <label htmlFor="rental-status">
          Trạng thái
          <select
            id="rental-status"
            value={status}
            onChange={(event) => {
              setStatus(event.target.value as RentalStatus | '');
              setOffset(0);
            }}
          >
            <option value="">Tất cả</option>
            {rentalStatuses.map((item) => (
              <option key={item} value={item}>
                {rentalStatusLabels[item]}
              </option>
            ))}
          </select>
        </label>
      </div>
      {!page && !error && <p role="status">Đang tải yêu cầu thuê…</p>}
      {error !== undefined && <LoadFailure error={error} retry={reload} />}
      {page?.items.length === 0 && (
        <p className="prop-card" role="status">
          {offset > 0
            ? 'Không còn yêu cầu nào ở trang này.'
            : status
              ? 'Không có yêu cầu nào ở trạng thái này.'
              : empty}
        </p>
      )}
      {page && page.items.length > 0 && (
        <ul className="prop-list">
          {page.items.map((item) => (
            <li key={item.id} className="prop-list-item">
              <div className="prop-list-head">
                <Link to={`${rentalListPaths[side]}/${item.id}`}>
                  {placeName(item.place)}
                </Link>
                <span className="prop-chip">
                  {rentalStatusLabels[item.status]}
                </span>
              </div>
              {side === 'landlord' && (
                <p>Tên hiển thị: {applicantName(item)}</p>
              )}
              <p>
                Từ {formatDate(item.terms.startDate)} đến{' '}
                {formatDate(item.terms.endDate)}, {item.terms.occupants} người,{' '}
                <span className="so-tien">
                  {rentText(item.terms.monthlyRent)}
                </span>
              </p>
              <p className="prop-muted">Gửi lúc {formatTime(item.createdAt)}</p>
            </li>
          ))}
        </ul>
      )}
      {page && (offset > 0 || page.total > page.limit) && (
        <div className="prop-actions">
          <button
            type="button"
            className="btn-secondary"
            disabled={offset === 0}
            onClick={() => setOffset(Math.max(0, offset - page.limit))}
          >
            Trang trước
          </button>
          <button
            type="button"
            className="btn-secondary"
            disabled={offset + page.limit >= page.total}
            onClick={() => setOffset(offset + page.limit)}
          >
            Trang sau
          </button>
          <span className="prop-muted">{page.total} yêu cầu</span>
        </div>
      )}
    </section>
  );
}

export function RentalRequestsPage({ side }: { readonly side: RentalSide }) {
  return (
    <PropertyAccess title={texts[side].title}>
      {(_account, request) => (
        <RentalRequests key={side} side={side} request={request} />
      )}
    </PropertyAccess>
  );
}

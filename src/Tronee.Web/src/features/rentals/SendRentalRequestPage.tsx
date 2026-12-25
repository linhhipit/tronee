import { useCallback, useState, type FormEvent } from 'react';
import { Link, useNavigate, useParams } from 'react-router';
import type { AccountRequest } from '../identity/accountRequest';
import { PropertyAccess } from '../properties/PropertyAccess';
import '../listings/listings.css';
import '../properties/properties.css';
import { LoadFailure, RentalTerms } from './RentalParts';
import {
  getRentalOffer,
  rentalErrorCode,
  rentalErrorMessage,
  sendRentalRequest,
  type RentalOffer,
  type RentalTarget,
} from './rentalsApi';
import {
  formatDate,
  periodError,
  placeAddress,
  placeName,
  rentalListPaths,
  rentText,
} from './rentalText';
import { useRentalData } from './useRentalData';

const title = 'Gửi yêu cầu thuê';

function RequestForm({
  offer,
  target,
  request,
  reload,
}: {
  readonly offer: RentalOffer;
  readonly target: RentalTarget;
  readonly request: AccountRequest;
  readonly reload: () => void;
}) {
  const navigate = useNavigate();
  const [startDate, setStartDate] = useState('');
  const [endDate, setEndDate] = useState('');
  const [occupants, setOccupants] = useState('1');
  const [checked, setChecked] = useState(false);
  const [sending, setSending] = useState(false);
  const [failure, setFailure] = useState<string | null>(null);

  const byOccupants = offer.prices.some((price) => price.occupants !== null);
  const count = Number(occupants);
  const validCount =
    Number.isSafeInteger(count) &&
    count > 0 &&
    (offer.maxOccupants === null || count <= offer.maxOccupants);
  const price = offer.prices.find(
    (item) => item.occupants === null || item.occupants === count,
  );
  const period = periodError(offer, startDate, endDate);
  const shown = checked ? period : null;
  const occupantsError = checked && (!validCount || !price);

  async function send(event: FormEvent) {
    event.preventDefault();
    if (sending) return;
    setChecked(true);
    setFailure(null);
    if (period || !validCount || !price) return;
    setSending(true);
    try {
      const sent = await sendRentalRequest(request, target, offer, {
        startDate,
        endDate,
        occupants: count,
        price,
      });
      void navigate(`${rentalListPaths.tenant}/${sent.id}`, { replace: true });
    } catch (error) {
      const code = rentalErrorCode(error);
      setFailure(
        code === 'rental_terms_changed'
          ? 'Điều khoản cho thuê vừa thay đổi nên yêu cầu chưa được gửi. Hãy xem lại điều khoản mới rồi gửi.'
          : rentalErrorMessage(
              error,
              'Chưa nhận được kết quả gửi. Hãy gửi lại, Tronee không tạo yêu cầu trùng.',
            ),
      );
      // The terms on the page may be the reason. The dates stay for another try.
      if (
        code === 'rental_terms_changed' ||
        code === 'rental_invalid_terms' ||
        code === 'rental_kyc_required'
      )
        reload();
      setSending(false);
    }
  }

  return (
    <form
      className="prop-card prop-form"
      noValidate
      onSubmit={(event) => void send(event)}
    >
      <h2>Thời gian và số người</h2>
      <div className="prop-two-col">
        <label htmlFor="rental-start">
          Ngày bắt đầu
          <input
            id="rental-start"
            type="date"
            required
            min={offer.earliestStartDate}
            value={startDate}
            aria-invalid={shown?.field === 'start'}
            aria-describedby="rental-period-help"
            onChange={(event) => setStartDate(event.target.value)}
          />
        </label>
        <label htmlFor="rental-end">
          Ngày trả phòng
          <input
            id="rental-end"
            type="date"
            required
            min={startDate || offer.earliestStartDate}
            value={endDate}
            aria-invalid={shown?.field === 'end'}
            aria-describedby="rental-period-help"
            onChange={(event) => setEndDate(event.target.value)}
          />
        </label>
      </div>
      {shown ? (
        <p id="rental-period-help" className="prop-field-error" role="alert">
          {shown.message}
        </p>
      ) : (
        <p id="rental-period-help" className="prop-hint">
          {offer.maximumMonths === null
            ? `Thuê ít nhất ${offer.minimumMonths} tháng.`
            : `Thuê từ ${offer.minimumMonths} đến ${offer.maximumMonths} tháng.`}
        </p>
      )}
      <label htmlFor="rental-occupants">
        Số người ở
        {byOccupants ? (
          <select
            id="rental-occupants"
            value={occupants}
            aria-invalid={occupantsError}
            onChange={(event) => setOccupants(event.target.value)}
          >
            {offer.prices.map((item) => (
              <option key={item.occupants} value={String(item.occupants)}>
                {item.occupants} người, {rentText(item.monthlyRent)}
              </option>
            ))}
          </select>
        ) : (
          <input
            id="rental-occupants"
            type="number"
            inputMode="numeric"
            min={1}
            max={offer.maxOccupants ?? undefined}
            value={occupants}
            aria-invalid={occupantsError}
            onChange={(event) => setOccupants(event.target.value)}
          />
        )}
      </label>
      {occupantsError && (
        <p className="prop-field-error" role="alert">
          {offer.maxOccupants === null
            ? 'Nhập số người ở, ít nhất 1 người.'
            : `Chọn số người ở từ 1 đến ${offer.maxOccupants}.`}
        </p>
      )}
      <h2>Điều khoản gửi kèm</h2>
      {price ? (
        <RentalTerms
          terms={{
            monthlyRent: price.monthlyRent,
            depositAmount: price.depositAmount,
            paymentDay: offer.paymentDay,
            rulesText: offer.rulesText,
          }}
        />
      ) : (
        <p>Chọn số người ở để xem tiền thuê và tiền cọc.</p>
      )}
      <p className="prop-hint">
        Gửi yêu cầu chưa giữ chỗ và chưa phải đặt cọc. Chủ trọ thấy tên hiển
        thị, ngày thuê, số người và các điều khoản này.
      </p>
      {failure && <p role="alert">{failure}</p>}
      <div className="prop-actions">
        <button type="submit" className="btn-primary" disabled={sending}>
          {sending ? 'Đang gửi…' : 'Gửi yêu cầu'}
        </button>
      </div>
    </form>
  );
}

function SendRentalRequest({ request }: { readonly request: AccountRequest }) {
  const { propertyId = '', roomId = null } = useParams();
  const load = useCallback(
    (signal: AbortSignal) =>
      getRentalOffer(request, { propertyId, roomId }, signal),
    [request, propertyId, roomId],
  );
  const { data: offer, error, reload } = useRentalData(load);
  const listing = `/tin-dang/${encodeURIComponent(propertyId)}${
    roomId === null ? '' : `/phong/${encodeURIComponent(roomId)}`
  }`;

  return (
    <section className="prop-page">
      <header className="prop-header">
        <h1>{title}</h1>
        {offer && (
          <>
            <p>
              <strong>{placeName(offer.place)}</strong>
            </p>
            <p className="prop-muted">{placeAddress(offer.place)}</p>
          </>
        )}
        <div className="prop-actions">
          <Link to={listing}>Xem tin đăng</Link>
        </div>
      </header>
      {!offer && !error && <p role="status">Đang tải điều khoản cho thuê…</p>}
      {error !== undefined && <LoadFailure error={error} retry={reload} />}
      {offer &&
        (offer.isOwner ? (
          <p className="prop-card">
            Đây là tài sản của bạn nên không thể gửi yêu cầu thuê.
          </p>
        ) : !offer.acceptsRequests ? (
          <p className="prop-card">Chỗ này hiện chưa nhận yêu cầu thuê.</p>
        ) : !offer.hasCurrentKyc ? (
          <div className="prop-card">
            <h2>Cần xác minh danh tính</h2>
            <p>
              Bạn cần xác minh danh tính trước khi gửi yêu cầu. Xong thì quay
              lại trang này, có thể thuê từ{' '}
              {formatDate(offer.earliestStartDate)}.
            </p>
            <div className="prop-actions">
              <Link className="btn-primary prop-link-btn" to="/kyc">
                Xác minh danh tính
              </Link>
            </div>
          </div>
        ) : (
          <RequestForm
            offer={offer}
            target={{ propertyId, roomId }}
            request={request}
            reload={reload}
          />
        ))}
    </section>
  );
}

export function SendRentalRequestPage() {
  return (
    <PropertyAccess title={title}>
      {(_account, request) => <SendRentalRequest request={request} />}
    </PropertyAccess>
  );
}

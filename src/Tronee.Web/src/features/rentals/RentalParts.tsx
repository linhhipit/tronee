import { formatVnd } from '../listings/listingText';
import { rentalErrorMessage, type RentalRequest } from './rentalsApi';
import { formatDate, rentText } from './rentalText';

export function LoadFailure({
  error,
  retry,
}: {
  readonly error: unknown;
  readonly retry: () => void;
}) {
  return (
    <div className="prop-card">
      <p role="alert">
        {rentalErrorMessage(
          error,
          'Chưa tải được dữ liệu. Hãy kiểm tra kết nối rồi thử lại.',
        )}
      </p>
      <div className="prop-actions">
        <button type="button" className="btn-secondary" onClick={retry}>
          Thử lại
        </button>
      </div>
    </div>
  );
}

export function RentalTerms({
  terms,
}: {
  readonly terms: Omit<
    RentalRequest['terms'],
    'startDate' | 'endDate' | 'occupants'
  > &
    Partial<RentalRequest['terms']>;
}) {
  return (
    <>
      <dl className="prop-details">
        {terms.startDate && terms.endDate && (
          <>
            <div>
              <dt>Ngày bắt đầu</dt>
              <dd>{formatDate(terms.startDate)}</dd>
            </div>
            <div>
              <dt>Ngày trả phòng</dt>
              <dd>{formatDate(terms.endDate)}</dd>
            </div>
          </>
        )}
        {terms.occupants !== undefined && (
          <div>
            <dt>Số người ở</dt>
            <dd>{terms.occupants} người</dd>
          </div>
        )}
        <div>
          <dt>Tiền thuê</dt>
          <dd className="so-tien">{rentText(terms.monthlyRent)}</dd>
        </div>
        <div>
          <dt>Tiền cọc</dt>
          <dd className="so-tien">{formatVnd(terms.depositAmount)}</dd>
        </div>
        <div>
          <dt>Ngày thanh toán</dt>
          <dd>Ngày {terms.paymentDay} mỗi tháng</dd>
        </div>
      </dl>
      <div>
        <h3>Nội quy</h3>
        <p className="listing-prose">
          {terms.rulesText ?? 'Chủ trọ chưa ghi nội quy.'}
        </p>
      </div>
    </>
  );
}

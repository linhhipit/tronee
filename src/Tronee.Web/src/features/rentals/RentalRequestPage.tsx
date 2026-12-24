import { useCallback, useState } from 'react';
import { Link, useParams } from 'react-router';
import type { AccountRequest } from '../identity/accountRequest';
import { PropertyAccess } from '../properties/PropertyAccess';
import { useOpenedNotice } from '../../shell/WebShell';
import '../listings/listings.css';
import '../properties/properties.css';
import { LoadFailure, RentalTerms } from './RentalParts';
import {
  changeRentalRequest,
  getRentalRequest,
  rentalErrorMessage,
  type RentalAction,
  type RentalRequest,
  type RentalSide,
} from './rentalsApi';
import {
  applicantName,
  formatTime,
  placeAddress,
  placeName,
  rentalListPaths,
  rentalStatusLabels,
} from './rentalText';
import { useRentalData } from './useRentalData';

const title = 'Chi tiết yêu cầu thuê';
const reasonLimit = 1000;

const questions = {
  withdraw: {
    open: 'Rút yêu cầu',
    text: 'Rút yêu cầu này? Chỗ đang giữ cho bạn, nếu có, sẽ được mở lại.',
    confirm: 'Xác nhận rút',
  },
  accept: {
    open: 'Chấp nhận',
    text: 'Chấp nhận sẽ giữ chỗ này cho người thuê trong 24 giờ. Quá hạn mà chưa có cọc, yêu cầu hết hạn và chỗ được mở lại. Thanh toán cọc chưa mở trên Tronee.',
    confirm: 'Xác nhận chấp nhận',
  },
  reject: {
    open: 'Từ chối',
    text: 'Người thuê sẽ thấy lý do này.',
    confirm: 'Xác nhận từ chối',
  },
} as const;
type ActionKind = keyof typeof questions;

function RentalDecision({
  kinds,
  run,
}: {
  readonly kinds: readonly ActionKind[];
  readonly run: (action: RentalAction) => Promise<void>;
}) {
  const [asked, setAsked] = useState<ActionKind | null>(null);
  const [reason, setReason] = useState('');
  const [missing, setMissing] = useState(false);
  const [busy, setBusy] = useState(false);

  if (!asked)
    return (
      <div className="prop-actions">
        {kinds.map((kind) => (
          <button
            key={kind}
            type="button"
            className={kind === 'accept' ? 'btn-primary' : 'btn-secondary'}
            onClick={() => setAsked(kind)}
          >
            {questions[kind].open}
          </button>
        ))}
      </div>
    );

  async function confirm(kind: ActionKind) {
    const text = reason.trim();
    if (kind === 'reject' && !text) {
      setMissing(true);
      return;
    }
    setBusy(true);
    await run(kind === 'reject' ? { kind, reason: text } : { kind });
    setBusy(false);
    setAsked(null);
  }

  return (
    <div className="prop-card prop-form">
      <p>{questions[asked].text}</p>
      {asked === 'reject' && (
        <>
          <label htmlFor="rental-reason">
            Lý do từ chối
            <textarea
              id="rental-reason"
              maxLength={reasonLimit}
              value={reason}
              aria-invalid={missing}
              onChange={(event) => {
                setReason(event.target.value);
                setMissing(false);
              }}
            />
          </label>
          {missing && (
            <p className="prop-field-error" role="alert">
              Hãy nhập lý do từ chối.
            </p>
          )}
        </>
      )}
      <div className="prop-actions">
        <button
          type="button"
          className="btn-primary"
          disabled={busy}
          onClick={() => void confirm(asked)}
        >
          {busy ? 'Đang gửi…' : questions[asked].confirm}
        </button>
        <button
          type="button"
          className="btn-secondary"
          disabled={busy}
          onClick={() => setAsked(null)}
        >
          Quay lại
        </button>
      </div>
    </div>
  );
}

function RentalProgress({ item }: { readonly item: RentalRequest }) {
  if (item.status === 'Accepted' && item.deposit)
    return (
      <div className="prop-sim-banner">
        <p>
          Chỗ được giữ đến {formatTime(item.deposit.paymentDeadlineAt)}. Quá hạn
          mà chưa có cọc, yêu cầu hết hạn và chỗ được mở lại.
        </p>
        <p>
          <strong>Thanh toán cọc chưa mở trên Tronee.</strong>
        </p>
      </div>
    );
  if (item.status === 'Rejected')
    return <p>Lý do từ chối: {item.rejectedReason}</p>;
  if (item.status === 'Expired')
    return (
      <p>
        {item.deposit
          ? 'Yêu cầu hết hạn vì đã quá hạn đặt cọc. Chỗ không còn được giữ.'
          : 'Yêu cầu hết hạn vì đã qua ngày bắt đầu mà chưa được trả lời.'}
      </p>
    );
  return null;
}

function RentalRequestDetail({
  side,
  request,
}: {
  readonly side: RentalSide;
  readonly request: AccountRequest;
}) {
  const { requestId = '' } = useParams();
  const load = useCallback(
    (signal: AbortSignal) => getRentalRequest(request, side, requestId, signal),
    [request, side, requestId],
  );
  const { data: item, error, reload, replace } = useRentalData(load);
  const [failure, setFailure] = useState<string | null>(null);
  useOpenedNotice(Boolean(item));

  async function run(action: RentalAction) {
    setFailure(null);
    try {
      replace(await changeRentalRequest(request, requestId, action));
    } catch (reason) {
      setFailure(
        rentalErrorMessage(
          reason,
          'Chưa nhận được kết quả. Hãy xem trạng thái hiện tại trước khi thử lại.',
        ),
      );
      // The other side or the time limit may have changed the request.
      reload();
    }
  }

  const kinds: readonly ActionKind[] = item?.canDecide
    ? ['accept', 'reject']
    : item?.canWithdraw
      ? ['withdraw']
      : [];

  return (
    <section className="prop-page">
      <header className="prop-header">
        <h1>{title}</h1>
        <div className="prop-actions">
          <Link to={rentalListPaths[side]}>Về danh sách yêu cầu</Link>
        </div>
      </header>
      {!item && !error && <p role="status">Đang tải yêu cầu thuê…</p>}
      {failure && <p role="alert">{failure}</p>}
      {error !== undefined && <LoadFailure error={error} retry={reload} />}
      {item && (
        <article className="prop-card">
          <div className="prop-list-head">
            <h2>{placeName(item.place)}</h2>
            <span className="prop-chip" role="status">
              {rentalStatusLabels[item.status]}
            </span>
          </div>
          <p className="prop-muted">{placeAddress(item.place)}</p>
          {side === 'landlord' && <p>Tên hiển thị: {applicantName(item)}</p>}
          <p className="prop-muted">Gửi lúc {formatTime(item.createdAt)}</p>
          <RentalProgress item={item} />
          <RentalTerms terms={item.terms} />
          {kinds.length > 0 && (
            <RentalDecision key={item.status} kinds={kinds} run={run} />
          )}
        </article>
      )}
    </section>
  );
}

export function RentalRequestPage({ side }: { readonly side: RentalSide }) {
  const { requestId } = useParams();
  return (
    <PropertyAccess title={title}>
      {(_account, request) => (
        <RentalRequestDetail
          key={`${side}:${requestId}`}
          side={side}
          request={request}
        />
      )}
    </PropertyAccess>
  );
}

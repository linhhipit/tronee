import { useEffect, useRef, useState, type FormEvent } from 'react';
import { Link, useParams } from 'react-router';
import type { AccountRequest } from '../identity/accountRequest';
import { IdentityError } from '../identity/identityApi';
import {
  capacityLabels,
  decideApplication,
  formatTime,
  getReviewApplication,
  isDecisionConflict,
  maxReasonLength,
  reviewErrorMessage,
  screeningLabels,
  statusLabels,
  typeLabels,
  type ReviewApplication,
} from './propertyReviewApi';
import { ReviewAccess } from './ReviewAccess';
import { ReviewDocuments } from './ReviewDocuments';
import './administration.css';

type FieldErrors = {
  readonly choice?: string;
  readonly authority?: string;
  readonly reason?: string;
  readonly exception?: string;
};

const money = new Intl.NumberFormat('vi-VN');

function Review({
  request,
  canResolveException,
  propertyId,
}: {
  readonly request: AccountRequest;
  // The API lets only these Admins approve documents that need a manual check.
  readonly canResolveException: boolean;
  readonly propertyId: string;
}) {
  const [attempt, setAttempt] = useState(0);
  const [application, setApplication] = useState<ReviewApplication | null>(
    null,
  );
  const [loadError, setLoadError] = useState<unknown>(null);
  const [loading, setLoading] = useState(true);

  const [choice, setApprove] = useState<boolean | null>(null);
  const [authorityConfirmed, setAuthorityConfirmed] = useState(false);
  const [reason, setReason] = useState('');
  const [exceptionReason, setExceptionReason] = useState('');
  const [errors, setErrors] = useState<FieldErrors>({});
  const [sending, setSending] = useState(false);
  const [notice, setNotice] = useState<{
    readonly text: string;
    readonly isError: boolean;
    // Shown once the application below is the one read after the decision.
    readonly reloaded?: string;
  } | null>(null);
  const inFlight = useRef(false);
  const confirmedAgainst = useRef<string | null>(null);
  const form = useRef<HTMLFormElement>(null);
  const outcome = useRef<HTMLParagraphElement>(null);

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    getReviewApplication(request, propertyId, signal).then(
      (next) => {
        if (signal.aborted) return;
        // The Admin confirmed these documents against this name, no others.
        const compared = JSON.stringify([
          next.property.version,
          next.property.evidenceId,
          next.applicantVerifiedName,
        ]);
        if (confirmedAgainst.current !== compared) setAuthorityConfirmed(false);
        confirmedAgainst.current = compared;
        setApplication(next);
        setLoadError(null);
        setLoading(false);
      },
      (error: unknown) => {
        if (signal.aborted) return;
        // Private data stays off screen once the server refuses to show it.
        setApplication(null);
        setLoadError(error);
        setLoading(false);
      },
    );
    return () => controller.abort();
  }, [attempt, propertyId, request]);

  useEffect(() => {
    if (notice) outcome.current?.focus();
  }, [notice]);

  function reload() {
    setLoading(true);
    setAttempt((n) => n + 1);
  }

  const back = <Link to="/quan-tri/duyet-tai-san">Về hàng chờ duyệt</Link>;
  const message = notice && (
    <p
      ref={outcome}
      tabIndex={-1}
      role={notice.isError ? 'alert' : 'status'}
      className="review-outcome"
    >
      {notice.text}
      {notice.reloaded &&
        (loading
          ? ' Đang tải lại hồ sơ…'
          : application && ` ${notice.reloaded}`)}
    </p>
  );

  if (!application) {
    return (
      <section className="review-page">
        <h1>Hồ sơ tài sản</h1>
        {message}
        {loading ? (
          <p role="status">Đang tải hồ sơ…</p>
        ) : (
          <>
            <p role="alert">{reviewErrorMessage(loadError)}</p>
            <button type="button" onClick={reload}>
              Thử lại
            </button>
          </>
        )}
        {back}
      </section>
    );
  }

  const {
    property,
    screening,
    screeningSimulated,
    applicantVerifiedName: applicantName,
    applicantIdentitySimulated: nameSimulated,
  } = application;
  const pending = property.status === 'Pending';
  const first = property.submission === 'FirstProperty';
  const manual =
    screening === 'RequiresManualReview' || screening === 'ManuallyCleared';

  const onlyReject = manual && !canResolveException;
  const approve = onlyReject && choice ? null : choice;
  // What is on screen may be about to change, so nothing is decided on it.
  const locked = loading || sending;

  function validate(): FieldErrors {
    return {
      ...(approve === null && {
        choice: onlyReject
          ? 'Chọn từ chối nếu hồ sơ không đạt.'
          : 'Chọn duyệt hoặc từ chối hồ sơ.',
      }),
      ...(approve &&
        !authorityConfirmed && {
          authority: 'Cần đối chiếu quyền cho thuê trước khi duyệt.',
        }),
      ...(!reason.trim() && { reason: 'Nhập lý do của quyết định.' }),
      ...(approve &&
        manual &&
        !exceptionReason.trim() && {
          exception: 'Nêu căn cứ chấp nhận giấy tờ này.',
        }),
    };
  }

  async function submit(event: FormEvent) {
    event.preventDefault();
    if (inFlight.current || loading) return;
    const found = validate();
    setErrors(found);
    const [firstError] = Object.keys(found);
    if (firstError || approve === null) {
      form.current
        ?.querySelector<HTMLElement>(`[name="${firstError}"]`)
        ?.focus();
      return;
    }
    inFlight.current = true;
    setSending(true);
    setNotice(null);
    try {
      const decided = await decideApplication(request, propertyId, {
        expectedVersion: property.version,
        evidenceId: property.evidenceId,
        approve,
        reason: reason.trim(),
        rentalAuthorityConfirmed: approve && authorityConfirmed,
        exceptionReason: approve && manual ? exceptionReason.trim() : null,
      });
      setApplication((shown) => shown && { ...shown, property: decided });
      setNotice({
        isError: false,
        text:
          decided.status === 'Rejected'
            ? 'Đã từ chối hồ sơ. Người nộp thấy lý do và có thể nộp lại.'
            : first
              ? 'Đã duyệt hồ sơ và cấp quyền Chủ trọ. Tài sản đang ẩn cho tới khi chủ trọ công khai.'
              : 'Đã duyệt hồ sơ. Tài sản đang ẩn cho tới khi chủ trọ công khai.',
      });
    } catch (error) {
      if (isDecisionConflict(error)) {
        setNotice({
          isError: true,
          text: 'Quyết định của bạn chưa được ghi vì hồ sơ vừa thay đổi hoặc đã có người xử lý.',
          reloaded: 'Dưới đây là bản mới nhất.',
        });
        reload();
      } else if (
        error instanceof IdentityError &&
        (error.status === 403 || error.status === 404)
      ) {
        // As for a refused read: private data leaves the screen.
        setApplication(null);
        setLoadError(error);
      } else if (
        error instanceof IdentityError &&
        (error.status < 500 || error.code === 'session_check_interrupted')
      ) {
        setNotice({ isError: true, text: reviewErrorMessage(error) });
      } else {
        // A lost reply does not say whether the decision was recorded.
        setNotice({
          isError: true,
          text: 'Chưa rõ quyết định đã được ghi hay chưa.',
          reloaded: 'Xem trạng thái hồ sơ bên dưới trước khi gửi lại.',
        });
        reload();
      }
    } finally {
      inFlight.current = false;
      setSending(false);
    }
  }

  return (
    <section className="review-page" aria-busy={loading}>
      <header>
        <h1>{property.name}</h1>
        <p>
          <span className="review-chip">{statusLabels[property.status]}</span>
        </p>
      </header>
      {message}

      <dl className="review-facts">
        <div>
          <dt>Loại hồ sơ</dt>
          <dd>{first ? 'Đăng ký chủ trọ đầu tiên' : 'Tài sản bổ sung'}</dd>
        </div>
        <div>
          <dt>Loại tài sản</dt>
          <dd>
            {typeLabels[property.propertyTypeCode] ?? property.propertyTypeCode}
          </dd>
        </div>
        <div>
          <dt>Tên đã xác minh của người nộp</dt>
          <dd>
            {applicantName ?? 'Chưa có'}
            {nameSimulated && (
              <>
                {' '}
                <span className="review-chip">Mô phỏng</span>
                <small className="review-note">
                  {application.applicantIdentityNotice ??
                    'Mô phỏng, không phải xác minh danh tính thật'}
                </small>
              </>
            )}
          </dd>
        </div>
        <div>
          <dt>Người nộp là</dt>
          <dd>
            {capacityLabels[application.applicantCapacity] ??
              application.applicantCapacity}
          </dd>
        </div>
        <div>
          <dt>Địa chỉ</dt>
          <dd>
            {[
              property.addressLine,
              application.wardName || `mã xã, phường ${property.wardCode}`,
              application.provinceName,
            ]
              .filter(Boolean)
              .join(', ')}
          </dd>
        </div>
        <div>
          <dt>Tọa độ</dt>
          <dd className="so-tien">
            {property.latitude}, {property.longitude}
          </dd>
        </div>
        {property.monthlyRent !== null && (
          <div>
            <dt>Giá thuê nguyên căn</dt>
            <dd className="so-tien">
              {money.format(property.monthlyRent)} ₫ / tháng
            </dd>
          </div>
        )}
      </dl>
      <p className="review-description">{property.description}</p>

      <h2>Kết quả sàng lọc</h2>
      <p>
        <strong>{screeningLabels[screening] ?? screening}</strong>{' '}
        {screeningSimulated && <span className="review-chip">Mô phỏng</span>}
      </p>
      {screeningSimulated && (
        <p className="review-note">
          {application.screeningNotice ??
            'Mô phỏng, không phải sàng lọc giấy tờ thật'}
        </p>
      )}

      <h2>Giấy tờ</h2>
      <ReviewDocuments
        key={property.evidenceId}
        request={request}
        propertyId={propertyId}
        documents={application.documents}
      />

      {!pending && (
        <>
          <h2>Kết quả xử lý</h2>
          <p>
            {statusLabels[property.status]}
            {property.reviewedAt && `, lúc ${formatTime(property.reviewedAt)}`}
          </p>
          {property.rejectedReason && <p>Lý do: {property.rejectedReason}</p>}
        </>
      )}

      {pending && (
        <form
          ref={form}
          className="review-form"
          noValidate
          aria-labelledby="review-decision"
          onSubmit={(event) => void submit(event)}
        >
          <h2 id="review-decision">Quyết định</h2>
          {onlyReject && (
            <p className="review-note">
              Giấy tờ này cần đối chiếu thủ công. Tài khoản của bạn chưa có
              quyền xác minh chủ trọ nên chỉ có thể từ chối. Để duyệt, hãy
              chuyển cho Admin có quyền đó.
            </p>
          )}
          <fieldset
            aria-describedby={errors.choice ? 'review-choice-error' : undefined}
          >
            <legend>Kết luận về hồ sơ</legend>
            {!onlyReject && (
              <label className="review-option">
                <input
                  type="radio"
                  name="choice"
                  disabled={locked}
                  checked={approve === true}
                  onChange={() => setApprove(true)}
                />
                <span>
                  Duyệt
                  {first && (
                    <small>Người nộp được cấp quyền Chủ trọ ngay sau đó.</small>
                  )}
                </span>
              </label>
            )}
            <label className="review-option">
              <input
                type="radio"
                name="choice"
                disabled={locked}
                checked={approve === false}
                onChange={() => setApprove(false)}
              />
              <span>
                Từ chối
                <small>Người nộp sửa hồ sơ và nộp lại được.</small>
              </span>
            </label>
            {errors.choice && (
              <span id="review-choice-error" className="review-error">
                {errors.choice}
              </span>
            )}
          </fieldset>

          {approve && (
            <div>
              <label className="review-option">
                <input
                  type="checkbox"
                  name="authority"
                  disabled={locked}
                  checked={authorityConfirmed}
                  aria-invalid={Boolean(errors.authority)}
                  aria-describedby={
                    errors.authority
                      ? 'review-authority-hint review-authority-error'
                      : 'review-authority-hint'
                  }
                  onChange={(event) =>
                    setAuthorityConfirmed(event.target.checked)
                  }
                />
                <span>Tôi đã đối chiếu quyền cho thuê trong giấy tờ</span>
              </label>
              <small id="review-authority-hint">
                {applicantName
                  ? `So tên ${applicantName} với tên người có quyền cho thuê trong giấy tờ.${nameSimulated ? ' Tên này là mô phỏng.' : ''}`
                  : 'Chưa có tên đã xác minh để so với giấy tờ.'}
              </small>
              {errors.authority && (
                <span id="review-authority-error" className="review-error">
                  {errors.authority}
                </span>
              )}
            </div>
          )}

          <label>
            Lý do
            <textarea
              name="reason"
              readOnly={locked}
              rows={3}
              maxLength={maxReasonLength}
              value={reason}
              aria-invalid={Boolean(errors.reason)}
              aria-describedby="review-reason-hint"
              onChange={(event) => setReason(event.target.value)}
            />
            <small id="review-reason-hint">
              {errors.reason ? (
                <span className="review-error">{errors.reason}</span>
              ) : approve === false ? (
                'Người nộp đọc được nội dung này.'
              ) : (
                'Lưu cùng quyết định.'
              )}
            </small>
          </label>

          {approve && manual && (
            <label>
              Căn cứ chấp nhận ngoại lệ
              <textarea
                name="exception"
                readOnly={locked}
                rows={3}
                maxLength={maxReasonLength}
                value={exceptionReason}
                aria-invalid={Boolean(errors.exception)}
                aria-describedby="review-exception-hint"
                onChange={(event) => setExceptionReason(event.target.value)}
              />
              <small id="review-exception-hint">
                {errors.exception ? (
                  <span className="review-error">{errors.exception}</span>
                ) : (
                  'Bắt buộc vì giấy tờ này cần đối chiếu thủ công.'
                )}
              </small>
            </label>
          )}

          <p className="review-note">Không thể sửa quyết định sau khi gửi.</p>
          <button type="submit" className="btn-primary" aria-disabled={locked}>
            {sending
              ? 'Đang gửi quyết định…'
              : approve === null
                ? 'Gửi quyết định'
                : approve
                  ? 'Duyệt hồ sơ'
                  : 'Từ chối hồ sơ'}
          </button>
        </form>
      )}
      {back}
    </section>
  );
}

export function PropertyReviewPage({ mfaPath }: { readonly mfaPath?: string }) {
  const { propertyId = '' } = useParams();
  return (
    <ReviewAccess title="Hồ sơ tài sản" mfaPath={mfaPath}>
      {({ session, profile, workspaces }, request) => (
        <Review
          key={`${session}:${profile.id}:${propertyId}`}
          request={request}
          canResolveException={workspaces.adminPermissions.includes(
            'landlord-verification',
          )}
          propertyId={propertyId}
        />
      )}
    </ReviewAccess>
  );
}

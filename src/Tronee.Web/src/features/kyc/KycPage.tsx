import {
  useCallback,
  useEffect,
  useRef,
  useState,
  type FormEvent,
} from 'react';
import { Link, Navigate } from 'react-router';
import type { AccountRequest } from '../identity/accountRequest';
import { IdentityError } from '../identity/identityApi';
import { useSessionAccount } from '../identity/sessionAccount';
import {
  completeKycSession,
  getKycStatus,
  kycErrorMessage,
  startKycSession,
} from './kycApi';
import type {
  KycCompleteSessionResponse,
  KycIdentitySummary,
  KycScenario,
  KycSessionView,
  KycStatus,
  KycStatusResponse,
} from './kycTypes';
import './kyc.css';

const statusLabels: Record<KycStatus, string> = {
  Unverified: 'Chưa xác minh',
  Pending: 'Đang chờ hoàn tất',
  Verified: 'Đã xác minh',
  Expired: 'Giấy tờ đã hết hạn',
  Revoked: 'Đã thu hồi',
};

const scenarioOptions: readonly {
  readonly value: KycScenario;
  readonly label: string;
  readonly description: string;
}[] = [
  {
    value: 'Approved',
    label: 'Xác minh đạt',
    description:
      'Ghi nhận kết quả KYC mô phỏng còn hiệu lực để tiếp tục nộp hồ sơ tài sản.',
  },
  {
    value: 'Rejected',
    label: 'Bị từ chối',
    description:
      'Kết thúc phiên mô phỏng với kết quả không đạt, không cấp KYC hiện hành.',
  },
  {
    value: 'ExpiredDocument',
    label: 'Giấy tờ đã hết hạn',
    description:
      'Ghi nhận giấy tờ mô phỏng đã quá hạn để kiểm tra nhánh yêu cầu xác minh lại.',
  },
];

const endedSessionCodes = new Set([
  'kyc_session_expired',
  'kyc_session_not_found',
  'kyc_session_already_completed',
]);

type LoadView =
  | { readonly kind: 'loading' }
  | { readonly kind: 'unavailable' }
  | { readonly kind: 'error'; readonly error: unknown }
  | { readonly kind: 'ready'; readonly data: KycStatusResponse };

function formatDateTime(value: string) {
  const parsed = new Date(value);
  if (Number.isNaN(parsed.getTime())) return value;
  return new Intl.DateTimeFormat('vi-VN', {
    dateStyle: 'medium',
    timeStyle: 'short',
  }).format(parsed);
}

function formatDateOnly(value: string) {
  const parts = value.split('-');
  if (parts.length !== 3) return value;
  return `${parts[2]}/${parts[1]}/${parts[0]}`;
}

function IdentityDetails({ identity }: { identity: KycIdentitySummary }) {
  return (
    <dl className="kyc-details">
      <div>
        <dt>Tên pháp lý mô phỏng</dt>
        <dd>{identity.legalName}</dd>
      </div>
      <div>
        <dt>Loại giấy tờ</dt>
        <dd>
          {identity.documentType}, {identity.issuingCountry}
        </dd>
      </div>
      <div>
        <dt>Ngày hết hạn giấy tờ</dt>
        <dd>
          {formatDateOnly(identity.documentExpiresOn)}
          {identity.isExpired ? ' (Đã hết hạn)' : ''}
        </dd>
      </div>
      <div>
        <dt>Thời điểm xác minh</dt>
        <dd>{formatDateTime(identity.verifiedAt)}</dd>
      </div>
      <div>
        <dt>Mã tham chiếu mô phỏng</dt>
        <dd>{identity.providerReference}</dd>
      </div>
    </dl>
  );
}

function Kyc({ request }: { readonly request: AccountRequest }) {
  const [loaded, setLoaded] = useState<{
    readonly tick: number;
    readonly view: Exclude<LoadView, { kind: 'loading' }>;
  } | null>(null);
  const [activeSession, setActiveSession] = useState<KycSessionView | null>(
    null,
  );
  const [scenario, setScenario] = useState<KycScenario>('Approved');
  const [lastOutcome, setLastOutcome] =
    useState<KycCompleteSessionResponse | null>(null);
  const [actionError, setActionError] = useState<unknown>(null);
  const [starting, setStarting] = useState(false);
  const [completing, setCompleting] = useState(false);
  const [reloadTick, setReloadTick] = useState(0);

  const mountedRef = useRef(true);
  const startInFlightRef = useRef(false);
  const completeInFlightRef = useRef(false);
  const statusHeadingRef = useRef<HTMLHeadingElement>(null);
  const scenarioHeadingRef = useRef<HTMLHeadingElement>(null);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  // The pressed button leaves the page with its block, so the focus goes to the
  // heading of the block that answers it.
  const [focusTarget, setFocusTarget] = useState<{
    readonly block: 'scenario' | 'status';
  } | null>(null);
  useEffect(() => {
    if (!focusTarget) return;
    (focusTarget.block === 'scenario'
      ? scenarioHeadingRef
      : statusHeadingRef
    ).current?.focus();
  }, [focusTarget]);

  const triggerReload = useCallback(() => {
    setActionError(null);
    setReloadTick((value) => value + 1);
  }, []);

  useEffect(() => {
    const tick = reloadTick;
    const controller = new AbortController();
    const { signal } = controller;
    getKycStatus(request, signal).then(
      (result) => {
        if (signal.aborted || !mountedRef.current) return;
        if (result.kind === 'unavailable') {
          setLoaded({ tick, view: { kind: 'unavailable' } });
          setActiveSession(null);
          return;
        }
        setLoaded({
          tick,
          view: { kind: 'ready', data: result.data },
        });
        setActiveSession(result.data.activeSession);
      },
      (error: unknown) => {
        if (signal.aborted || !mountedRef.current) return;
        setLoaded({ tick, view: { kind: 'error', error } });
      },
    );
    return () => controller.abort();
  }, [reloadTick, request]);

  const view: LoadView =
    loaded?.tick === reloadTick ? loaded.view : { kind: 'loading' };

  async function handleStartSession() {
    if (startInFlightRef.current || completeInFlightRef.current) return;
    startInFlightRef.current = true;
    setStarting(true);
    setActionError(null);
    setLastOutcome(null);
    try {
      const response = await startKycSession(request);
      if (!mountedRef.current) return;
      setActiveSession(response.session);
      setFocusTarget({ block: 'scenario' });
      setLoaded((current) =>
        current && current.view.kind === 'ready'
          ? {
              tick: reloadTick,
              view: {
                kind: 'ready',
                data: {
                  ...current.view.data,
                  notice: response.notice,
                  activeSession: response.session,
                  status:
                    current.view.data.status === 'Unverified'
                      ? 'Pending'
                      : current.view.data.status,
                },
              },
            }
          : current,
      );
    } catch (error) {
      if (!mountedRef.current) return;
      setActionError(error);
    } finally {
      startInFlightRef.current = false;
      if (mountedRef.current) setStarting(false);
    }
  }

  async function handleComplete(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (
      !activeSession ||
      completeInFlightRef.current ||
      startInFlightRef.current
    ) {
      return;
    }
    completeInFlightRef.current = true;
    setCompleting(true);
    setActionError(null);
    try {
      const result = await completeKycSession(
        request,
        activeSession.sessionId,
        scenario,
      );
      if (!mountedRef.current) return;
      setLastOutcome(result);
      setFocusTarget({ block: 'status' });
      setActiveSession(null);
      setLoaded({
        tick: reloadTick,
        view: {
          kind: 'ready',
          data: {
            simulated: true,
            notice: result.notice,
            hasCurrentKyc: result.hasCurrentKyc,
            status: result.status,
            identity: result.identity,
            activeSession: null,
          },
        },
      });
    } catch (error) {
      if (!mountedRef.current) return;
      setActionError(error);
      if (error instanceof IdentityError && endedSessionCodes.has(error.code)) {
        // This session accepts no more results. Read the current state so the
        // user can start a new one.
        setActiveSession(null);
        setReloadTick((value) => value + 1);
      }
    } finally {
      completeInFlightRef.current = false;
      if (mountedRef.current) setCompleting(false);
    }
  }

  return (
    <section className="kyc-page" aria-labelledby="kyc-heading">
      <header className="kyc-header">
        <div className="kyc-title-row">
          <h1 id="kyc-heading">Xác minh danh tính (KYC)</h1>
          {view.kind === 'ready' && (
            <span className="kyc-sim-badge">Mô phỏng</span>
          )}
        </div>
        {view.kind === 'ready' && (
          <p className="kyc-sim-banner" role="note">
            <strong>Chế độ Mô phỏng:</strong> {view.data.notice}. Không nhập số
            CCCD, ảnh hay dữ liệu cá nhân thật tại màn hình này.
          </p>
        )}
      </header>

      {view.kind === 'loading' && (
        <p role="status">Đang tải trạng thái xác minh danh tính…</p>
      )}

      {view.kind === 'unavailable' && (
        <div className="kyc-panel" role="status">
          <h2>Xác minh danh tính hiện chưa khả dụng</h2>
          <p>
            Máy chủ hiện chưa bật dịch vụ xác minh danh tính (KYC). Bạn chưa thể
            thực hiện bước này lúc này.
          </p>
          <div className="kyc-actions">
            <button
              type="button"
              className="btn-secondary"
              onClick={triggerReload}
            >
              Kiểm tra lại
            </button>
            <Link to="/">Về trang chủ</Link>
          </div>
        </div>
      )}

      {view.kind === 'error' && (
        <div className="kyc-panel">
          <p role="alert">{kycErrorMessage(view.error)}</p>
          <button
            type="button"
            className="btn-secondary"
            onClick={triggerReload}
          >
            Thử lại
          </button>
        </div>
      )}

      {view.kind === 'ready' && (
        <>
          <div className="kyc-panel" aria-labelledby="kyc-status-heading">
            <h2 id="kyc-status-heading" ref={statusHeadingRef} tabIndex={-1}>
              Trạng thái hiện tại
            </h2>
            <p className="kyc-status-line" role="status">
              <strong>{statusLabels[view.data.status]}</strong>
              <span>
                {view.data.hasCurrentKyc
                  ? 'Đủ điều kiện KYC để nộp hồ sơ tài sản.'
                  : 'Cần hoàn tất KYC còn hiệu lực trước khi nộp hồ sơ đăng ký chủ trọ hoặc tài sản.'}
              </span>
            </p>
            {view.data.identity && (
              <IdentityDetails identity={view.data.identity} />
            )}
            {lastOutcome && (
              <p className="kyc-result-note" role="status">
                Đã hoàn tất phiên mô phỏng:{' '}
                {
                  scenarioOptions.find(
                    ({ value }) => value === lastOutcome.scenario,
                  )?.label
                }
                .
              </p>
            )}
            {view.data.hasCurrentKyc && (
              <div className="kyc-actions">
                <Link
                  className="btn-primary kyc-link-cta"
                  to="/tai-san/nop-ho-so"
                >
                  Nộp hồ sơ tài sản
                </Link>
              </div>
            )}
          </div>

          {actionError !== null && (
            <p role="alert">{kycErrorMessage(actionError)}</p>
          )}

          {!activeSession ? (
            <div className="kyc-panel" aria-labelledby="kyc-start-heading">
              <h2 id="kyc-start-heading">Thực hiện phiên KYC mô phỏng</h2>
              <p>
                Hệ thống sẽ tạo phiên mô phỏng với dữ liệu giả trên máy chủ để
                bạn chọn kịch bản kết quả.
              </p>
              <div className="kyc-actions">
                <button
                  type="button"
                  className={
                    view.data.hasCurrentKyc ? 'btn-secondary' : 'btn-primary'
                  }
                  disabled={starting}
                  aria-disabled={starting}
                  onClick={() => void handleStartSession()}
                >
                  {starting
                    ? 'Đang tạo phiên mô phỏng…'
                    : view.data.hasCurrentKyc
                      ? 'Chạy lại phiên mô phỏng'
                      : 'Bắt đầu xác minh mô phỏng'}
                </button>
                <button
                  type="button"
                  className="btn-secondary"
                  disabled={starting}
                  aria-disabled={starting}
                  onClick={triggerReload}
                >
                  Tải lại trạng thái
                </button>
              </div>
            </div>
          ) : (
            <form
              className="kyc-panel kyc-form"
              onSubmit={(event) => void handleComplete(event)}
              aria-labelledby="kyc-scenario-heading"
              aria-busy={completing}
            >
              <h2
                id="kyc-scenario-heading"
                ref={scenarioHeadingRef}
                tabIndex={-1}
              >
                Chọn kịch bản mô phỏng
              </h2>
              <p className="kyc-meta">
                Phiên mô phỏng: <code>{activeSession.providerSessionId}</code>
                {activeSession.expiresAt
                  ? `, hết hạn lúc ${formatDateTime(activeSession.expiresAt)}`
                  : ''}
              </p>
              <fieldset className="kyc-fieldset">
                <legend>Kết quả mô phỏng muốn áp dụng</legend>
                {scenarioOptions.map((item) => (
                  <label key={item.value} className="kyc-radio-option">
                    <input
                      type="radio"
                      name="kycScenario"
                      value={item.value}
                      checked={scenario === item.value}
                      disabled={completing}
                      onChange={() => setScenario(item.value)}
                    />
                    <span className="kyc-radio-copy">
                      <strong>{item.label}</strong>
                      <span>{item.description}</span>
                    </span>
                  </label>
                ))}
              </fieldset>
              <div className="kyc-actions">
                <button
                  type="submit"
                  className="btn-primary"
                  disabled={completing}
                  aria-disabled={completing}
                >
                  {completing ? 'Đang ghi nhận kết quả…' : 'Hoàn tất kịch bản'}
                </button>
              </div>
            </form>
          )}
        </>
      )}
    </section>
  );
}

export function KycPage() {
  const { session, state, account, request } = useSessionAccount();

  // Another session or another account starts from its own state.
  if (account && request) {
    return (
      <Kyc key={`${account.session}:${account.profile.id}`} request={request} />
    );
  }
  if (state.kind === 'guest' || state.kind === 'expired') {
    // The shell keeps the way back here.
    return <Navigate to="/dang-nhap" replace />;
  }
  return (
    <section className="kyc-page" aria-labelledby="kyc-heading">
      <h1 id="kyc-heading">Xác minh danh tính (KYC)</h1>
      {state.kind === 'error' ? (
        <>
          <p role="alert">Không thể xác định phiên đăng nhập hiện tại.</p>
          <div className="kyc-actions">
            <button
              type="button"
              className="btn-secondary"
              onClick={() => void session.restore()}
            >
              Thử lại
            </button>
            <Link to="/dang-nhap">Về trang đăng nhập</Link>
          </div>
        </>
      ) : (
        <p role="status">Đang kiểm tra phiên đăng nhập…</p>
      )}
    </section>
  );
}

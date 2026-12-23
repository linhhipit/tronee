import {
  useEffect,
  useLayoutEffect,
  useRef,
  useState,
  type FormEvent,
} from 'react';
import { Link, Navigate, useLocation, useNavigate } from 'react-router';
import { adminMfaPath } from '../access/adminMfaApi.ts';
import { useAccountSession } from './AccountSession';
import { IdentityError } from './identityApi';
import type { AccountSession } from './session';
import './account.css';

const emailLabel = 'Địa chỉ email';
const registrationMessage =
  'Nếu địa chỉ này có thể nhận thư xác minh, hãy kiểm tra hộp thư và mục thư rác.';
const resendMessage =
  'Nếu địa chỉ này đủ điều kiện, Tronee sẽ gửi thư xác minh mới. Hãy kiểm tra hộp thư và mục thư rác.';

export function accountErrorMessage(error: unknown) {
  if (error instanceof IdentityError) {
    switch (error.code) {
      case 'credentials_invalid':
        return 'Email hoặc mật khẩu chưa đúng. Hãy kiểm tra rồi đăng nhập lại.';
      case 'email_verification_required':
        return 'Hãy xác minh email trước khi đăng nhập.';
      case 'registration_invalid':
        return 'Hãy kiểm tra tên hiển thị, địa chỉ email và mật khẩu rồi thử lại.';
      case 'email_invalid':
        return 'Hãy nhập địa chỉ email hợp lệ.';
      case 'verification_link_invalid':
        return 'Mã xác minh không hợp lệ hoặc đã hết hạn. Hãy yêu cầu gửi lại thư.';
      case 'session_lock_unavailable':
        return 'Chưa thể đồng bộ phiên giữa các tab. Hãy cho phép trình duyệt lưu dữ liệu trang rồi thử lại.';
      case 'session_check_interrupted':
        return 'Việc kiểm tra phiên bị gián đoạn. Hãy thử lại.';
      case 'logout_session_unverified':
        return 'Không thể xác định phiên cần đăng xuất. Hãy thử lại hoặc đăng nhập lại.';
      case 'session_superseded':
        return 'Trình duyệt đang dùng một phiên khác. Hãy thử lại thu hồi hoặc tiếp tục với phiên hiện tại.';
      case 'logout_revocation_pending':
        return 'Hãy thử lại thu hồi phiên khi có kết nối mạng.';
      case 'write_completed_session_changed':
        return 'Thao tác đã hoàn tất nhưng phiên đã thay đổi. Hãy kiểm tra kết quả trước khi thử lại.';
    }
    if (error.status === 429)
      return 'Bạn đã gửi quá nhiều yêu cầu. Hãy chờ rồi thử lại.';
    if (error.status === 401)
      return 'Phiên đã hết hạn. Hãy đăng nhập lại để tiếp tục.';
  }
  return 'Chưa thể kết nối với Tronee. Hãy kiểm tra kết nối rồi thử lại.';
}

export function logoutErrorMessage(error: unknown) {
  return `Chưa đăng xuất xong vì máy chủ chưa xác nhận thu hồi phiên. ${accountErrorMessage(error)}`;
}

// An error belongs to the visit that started the action. A later visit does not show
// it, whether it arrives late or was already on screen. See usePageGuard.
function useAccountAction() {
  const location = useLocation();
  const running = useRef(false);
  const [pending, setPending] = useState(false);
  const [failure, setFailure] = useState<{
    error: unknown;
    location: typeof location;
  } | null>(null);
  async function run(action: () => Promise<void>) {
    if (running.current) return;
    running.current = true;
    setPending(true);
    setFailure(null);
    try {
      await action();
    } catch (error) {
      setFailure({ error, location });
    } finally {
      running.current = false;
      setPending(false);
    }
  }
  const error = failure?.location === location ? failure.error : null;
  return { pending, error, run };
}

// Tells a slow action whether the visit that started it is still on screen.
// Every navigation creates a new location object, also to the same path or back to
// an earlier history entry, where the pathname or even location.key repeats.
function usePageGuard() {
  const location = useLocation();
  const shown = useRef<typeof location | null>(null);
  useLayoutEffect(() => {
    shown.current = location;
    return () => {
      shown.current = null;
    };
  }, [location]);
  return () => shown.current === location;
}

function ActionError({ error }: { error: unknown }) {
  return error ? <p role="alert">{accountErrorMessage(error)}</p> : null;
}

function validForm(event: FormEvent<HTMLFormElement>) {
  event.preventDefault();
  const input =
    event.currentTarget.querySelector<HTMLInputElement>('input:invalid');
  if (input) {
    const copy: Record<string, string> = {
      email: 'Hãy nhập địa chỉ email hợp lệ, tối đa 254 ký tự ASCII.',
      password:
        input.minLength > 0
          ? 'Hãy nhập mật khẩu từ 15 đến 128 ký tự.'
          : 'Hãy nhập mật khẩu của bạn, tối đa 128 ký tự.',
      displayName: 'Hãy nhập tên hiển thị, tối đa 100 ký tự.',
      verificationCode: 'Hãy nhập mã 43 ký tự từ liên kết trong email.',
    };
    input.setCustomValidity(
      copy[input.name] ?? 'Hãy kiểm tra giá trị vừa nhập.',
    );
    input.reportValidity();
    input.focus();
    return false;
  }
  return true;
}

function EmailField({ id }: { id: string }) {
  return (
    <label htmlFor={id}>
      {emailLabel}
      <input
        id={id}
        name="email"
        type="email"
        autoComplete="email"
        maxLength={254}
        required
        onInput={(event) => event.currentTarget.setCustomValidity('')}
      />
    </label>
  );
}

function PasswordField({ registration }: { registration: boolean }) {
  return (
    <label htmlFor="account-password">
      Mật khẩu
      {registration && <span id="password-rule">Từ 15 đến 128 ký tự.</span>}
      <input
        id="account-password"
        name="password"
        type="password"
        required
        autoComplete={registration ? 'new-password' : 'current-password'}
        minLength={registration ? 15 : undefined}
        maxLength={128}
        aria-describedby={registration ? 'password-rule' : undefined}
        onInput={(event) => event.currentTarget.setCustomValidity('')}
      />
    </label>
  );
}

// An Admin session has no menu until it passes MFA, so it goes there first.
function homePath(session: AccountSession) {
  const state = session.snapshot();
  return state.kind === 'active' && state.account.workspaces.requiresAdminMfa
    ? adminMfaPath
    : '/';
}

export function LoginPage() {
  const { session, state } = useAccountSession();
  const navigate = useNavigate();
  const onPage = usePageGuard();
  const action = useAccountAction();

  function submit(event: FormEvent<HTMLFormElement>) {
    if (!validForm(event)) return;
    const data = new FormData(event.currentTarget);
    void action.run(async () => {
      await session.login({
        email: String(data.get('email')),
        password: String(data.get('password')),
      });
      if (onPage()) void navigate(homePath(session), { replace: true });
    });
  }

  if (state.kind === 'active' && !action.pending) {
    return <Navigate to={homePath(session)} replace />;
  }
  return (
    <div className="account-flow">
      <h1>Đăng nhập</h1>
      {((state.kind === 'loading' && !action.pending) ||
        state.kind === 'checking' ||
        state.kind === 'error' ||
        state.kind === 'expired') && <SessionRecovery showLoginLink={false} />}
      {(state.kind === 'signing-out' || state.kind === 'logout-error') && (
        <LogoutRecovery showLoginLink={false} />
      )}
      <form
        className="account-form"
        noValidate
        onSubmit={submit}
        aria-label="Đăng nhập"
        aria-busy={action.pending}
      >
        <EmailField id="login-email" />
        <PasswordField registration={false} />
        <ActionError error={action.error} />
        <button
          className="btn-primary"
          type="submit"
          aria-disabled={
            action.pending ||
            state.kind === 'loading' ||
            state.kind === 'checking' ||
            state.kind === 'signing-out'
          }
          disabled={
            (state.kind === 'loading' ||
              state.kind === 'checking' ||
              state.kind === 'signing-out') &&
            !action.pending
          }
        >
          {action.pending ? 'Đang đăng nhập…' : 'Đăng nhập'}
        </button>
      </form>
      <div className="account-links">
        <Link to="/dang-ky">Đăng ký tài khoản</Link>
        <Link to="/xac-minh-email">Xác minh email</Link>
      </div>
    </div>
  );
}

export function RegisterPage() {
  const { session } = useAccountSession();
  const navigate = useNavigate();
  const onPage = usePageGuard();
  const action = useAccountAction();

  function submit(event: FormEvent<HTMLFormElement>) {
    if (!validForm(event)) return;
    const data = new FormData(event.currentTarget);
    void action.run(async () => {
      await session.api.register({
        displayName: String(data.get('displayName')).trim(),
        email: String(data.get('email')),
        password: String(data.get('password')),
      });
      if (!onPage()) return;
      void navigate('/xac-minh-email', {
        replace: true,
        state: { registered: true },
      });
    });
  }

  return (
    <div className="account-flow">
      <h1>Đăng ký</h1>
      <p>Sau khi đăng ký, xác minh email để dùng tài khoản Người thuê.</p>
      <form
        className="account-form"
        noValidate
        onSubmit={submit}
        aria-label="Đăng ký"
        aria-busy={action.pending}
      >
        <label htmlFor="register-name">
          Tên hiển thị
          <input
            id="register-name"
            name="displayName"
            type="text"
            autoComplete="nickname"
            required
            maxLength={100}
            pattern=".*\S.*"
            onInput={(event) => event.currentTarget.setCustomValidity('')}
          />
        </label>
        <EmailField id="register-email" />
        <PasswordField registration />
        <ActionError error={action.error} />
        <button
          className="btn-primary"
          type="submit"
          aria-disabled={action.pending}
        >
          {action.pending ? 'Đang gửi đăng ký…' : 'Tạo tài khoản'}
        </button>
      </form>
      <Link to="/dang-nhap">Đăng nhập</Link>
    </div>
  );
}

function verificationToken() {
  const value = new URLSearchParams(window.location.hash.slice(1)).get('token');
  return value?.slice(0, 44) ?? '';
}

export function VerifyEmailPage() {
  const { session } = useAccountSession();
  const location = useLocation();
  const codeField = useRef<HTMLInputElement>(null);
  const [verified, setVerified] = useState(false);
  const verify = useAccountAction();
  const resend = useAccountAction();
  const [sent, setSent] = useState(false);
  const [remaining, setRemaining] = useState(0);
  const until = useRef(0);

  useLayoutEffect(() => {
    function consumeFragment() {
      const value = verificationToken();
      if (!value) return;
      // Keep the email token only in this field and remove it from the address bar/history.
      window.history.replaceState(
        window.history.state,
        '',
        window.location.pathname,
      );
      if (codeField.current) codeField.current.value = value;
    }
    consumeFragment();
    window.addEventListener('hashchange', consumeFragment);
    return () => window.removeEventListener('hashchange', consumeFragment);
  }, [location.key]);

  useEffect(() => {
    if (remaining <= 0) return;
    const timer = window.setTimeout(
      () =>
        setRemaining(
          Math.max(0, Math.ceil((until.current - Date.now()) / 1000)),
        ),
      1000,
    );
    return () => window.clearTimeout(timer);
  }, [remaining]);

  function checkCode(event: FormEvent<HTMLFormElement>) {
    if (!validForm(event)) return;
    const code = String(
      new FormData(event.currentTarget).get('verificationCode'),
    ).trim();
    void verify.run(async () => {
      await session.api.verify(code);
      setVerified(true);
    });
  }

  function startWait(seconds: number) {
    until.current = Date.now() + seconds * 1000;
    setRemaining(seconds);
  }

  function resendCode(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (Date.now() < until.current || !validForm(event)) return;
    const email = String(new FormData(event.currentTarget).get('email'));
    void resend.run(async () => {
      setSent(false);
      try {
        await session.api.resend(email);
      } catch (error) {
        if (error instanceof IdentityError && error.status === 429) {
          startWait(Math.max(60, error.retryAfter));
        }
        throw error;
      }
      startWait(60);
      setSent(true);
    });
  }

  return (
    <div className="account-flow">
      <h1>Xác minh email</h1>
      {verified ? (
        <>
          <p role="status">Email đã được xác minh. Bạn có thể đăng nhập.</p>
          <Link to="/dang-nhap">Đăng nhập</Link>
        </>
      ) : (
        <>
          <p>
            {location.state?.registered
              ? registrationMessage
              : 'Mở liên kết trong email hoặc nhập mã xác minh từ liên kết.'}
          </p>
          <form
            className="account-form"
            noValidate
            onSubmit={checkCode}
            aria-label="Xác minh email"
            aria-busy={verify.pending}
          >
            <label htmlFor="verification-code">
              Mã xác minh
              <input
                id="verification-code"
                name="verificationCode"
                type="text"
                ref={codeField}
                autoComplete="one-time-code"
                autoCapitalize="none"
                spellCheck={false}
                required
                maxLength={44}
                pattern="(?:[A-Za-z0-9_]|-){43}"
                onInput={(event) => event.currentTarget.setCustomValidity('')}
              />
            </label>
            <ActionError error={verify.error} />
            <button
              type="submit"
              className="btn-primary"
              aria-disabled={verify.pending}
            >
              {verify.pending ? 'Đang xác minh…' : 'Xác minh email'}
            </button>
          </form>
          <section className="account-resend" aria-labelledby="resend-heading">
            <h2 id="resend-heading">Gửi lại thư xác minh</h2>
            <p>
              Mỗi địa chỉ có thể yêu cầu gửi lại tối đa 5 lần trong 24 giờ, cách
              nhau ít nhất 60 giây.
            </p>
            <form
              className="account-form"
              noValidate
              onSubmit={resendCode}
              aria-label="Gửi lại thư xác minh"
              aria-busy={resend.pending}
            >
              <EmailField id="resend-email" />
              <ActionError error={resend.error} />
              {sent && <p role="status">{resendMessage}</p>}
              <button
                type="submit"
                className="btn-secondary"
                aria-disabled={resend.pending || remaining > 0}
                aria-describedby={remaining > 0 ? 'resend-wait' : undefined}
              >
                {resend.pending ? 'Đang gửi yêu cầu…' : 'Gửi lại thư'}
              </button>
              {remaining > 0 && (
                <p id="resend-wait">Có thể gửi lại sau {remaining} giây.</p>
              )}
            </form>
          </section>
          <Link to="/dang-nhap">Về đăng nhập</Link>
        </>
      )}
    </div>
  );
}

function LogoutRecovery({
  onStart,
  onCompleted,
  onSettled,
  showLoginLink = true,
}: {
  onStart?: () => void;
  onCompleted?: (logoutId: number) => void;
  onSettled?: (completed: boolean) => void;
  showLoginLink?: boolean;
}) {
  const { session, state } = useAccountSession();
  const retry = useAccountAction();
  const resume = useAccountAction();
  if (state.kind === 'signing-out') {
    return (
      <>
        <p role="status">Đang đăng xuất và thu hồi phiên trên máy chủ…</p>
        {showLoginLink && (
          <div className="account-links">
            <Link to="/dang-nhap">Đăng nhập lại</Link>
          </div>
        )}
      </>
    );
  }
  if (state.kind !== 'logout-error') return null;
  return (
    <>
      <p role="alert">{logoutErrorMessage(state.error)}</p>
      <div className="account-links">
        <button
          type="button"
          className="btn-secondary"
          disabled={retry.pending || resume.pending}
          aria-disabled={retry.pending || resume.pending}
          onClick={() =>
            void retry.run(async () => {
              onStart?.();
              let completed = false;
              try {
                const result = await session.logout();
                if (result.status === 'completed') {
                  completed = true;
                  onCompleted?.(result.id);
                }
              } finally {
                onSettled?.(completed);
              }
            })
          }
        >
          {retry.pending ? 'Đang thu hồi phiên…' : 'Thử lại thu hồi'}
        </button>
        <button
          type="button"
          className="btn-secondary"
          disabled={resume.pending || retry.pending}
          aria-disabled={resume.pending || retry.pending}
          onClick={() =>
            void resume.run(async () => {
              await session.restore();
            })
          }
        >
          {resume.pending ? 'Đang kiểm tra phiên…' : 'Tiếp tục phiên'}
        </button>
        {showLoginLink && <Link to="/dang-nhap">Đăng nhập lại</Link>}
      </div>
    </>
  );
}

export function SessionRecovery({
  showLoginLink = true,
}: {
  showLoginLink?: boolean;
} = {}) {
  const { session, state } = useAccountSession();
  const resume = useAccountAction();
  if (state.kind === 'signing-out' || state.kind === 'logout-error') {
    return <LogoutRecovery showLoginLink={showLoginLink} />;
  }
  if (state.kind === 'expired') {
    return (
      <>
        <p role="status">
          Phiên của bạn đã kết thúc. Tiếp tục với phiên hiện tại hoặc đăng nhập
          lại.
        </p>
        <div className="account-links">
          <button
            type="button"
            className="btn-secondary"
            aria-disabled={resume.pending}
            onClick={() =>
              void resume.run(async () => {
                await session.restore();
              })
            }
          >
            {resume.pending
              ? 'Đang kiểm tra phiên…'
              : 'Tiếp tục với phiên hiện tại'}
          </button>
          {showLoginLink && <Link to="/dang-nhap">Đăng nhập lại</Link>}
        </div>
      </>
    );
  }
  return state.kind === 'loading' || state.kind === 'checking' ? (
    <p role="status">Đang kiểm tra phiên…</p>
  ) : state.kind === 'error' ? (
    <>
      <ActionError error={state.error} />
      <button
        type="button"
        className="btn-secondary"
        onClick={() => void session.restore()}
      >
        Thử lại phiên
      </button>
    </>
  ) : null;
}

export function AccountPage({
  switching = false,
  onSignedOut,
}: {
  switching?: boolean;
  onSignedOut?: () => void;
}) {
  const { state, session } = useAccountSession();
  const navigate = useNavigate();
  const onPage = usePageGuard();
  const action = useAccountAction();
  const [signingOutHere, setSigningOutHere] = useState(false);
  const completedLogoutId = useRef<number | null>(null);
  const heading = switching ? 'Đổi tài khoản' : 'Tài khoản';

  function finishSignOut() {
    void navigate(switching ? '/dang-nhap' : '/', {
      replace: true,
      state: { signedOut: !switching },
    });
  }

  function completeSignOut(logoutId: number) {
    if (completedLogoutId.current === logoutId) return;
    completedLogoutId.current = logoutId;
    if (!onPage()) {
      // A later visit handles the guest state by itself instead of waiting here.
      setSigningOutHere(false);
      return;
    }
    if (!switching) onSignedOut?.();
    finishSignOut();
  }

  if (state.kind === 'signing-out' || state.kind === 'logout-error') {
    return (
      <div className="account-flow">
        <h1>{heading}</h1>
        <LogoutRecovery
          onStart={() => {
            setSigningOutHere(true);
          }}
          onCompleted={completeSignOut}
          onSettled={(completed) => {
            if (!completed) setSigningOutHere(false);
          }}
        />
      </div>
    );
  }
  if (state.kind === 'guest' && signingOutHere) {
    // Single navigation path: completeSignOut() navigates once when logout()
    // resolves 'completed', avoiding a competing <Navigate> during the gap.
    return (
      <div className="account-flow">
        <h1>{heading}</h1>
        <p role="status">Đang hoàn tất đăng xuất…</p>
      </div>
    );
  }
  if (
    state.kind === 'loading' ||
    state.kind === 'checking' ||
    state.kind === 'error' ||
    state.kind === 'expired'
  ) {
    return (
      <div className="account-flow">
        <h1>{heading}</h1>
        <SessionRecovery />
      </div>
    );
  }
  if (state.kind !== 'active') return <Navigate to="/dang-nhap" replace />;

  return (
    <div className="account-flow">
      <h1>{heading}</h1>
      <dl className="account-details">
        <div>
          <dt>Tên hiển thị</dt>
          <dd>{state.account.profile.displayName}</dd>
        </div>
        <div>
          <dt>Email đã xác minh</dt>
          <dd>{state.account.profile.email}</dd>
        </div>
      </dl>
      {switching && (
        <p>
          Đăng xuất khỏi tài khoản hiện tại để đăng nhập bằng tài khoản khác.
        </p>
      )}
      {state.account.workspaces.requiresAdminMfa && (
        <p>
          Không gian quản trị cần xác thực hai lớp.{' '}
          <Link to={adminMfaPath}>Xác thực ngay</Link>
        </p>
      )}
      <ActionError error={action.error} />
      <div className="account-links">
        <button
          type="button"
          className="btn-secondary"
          disabled={action.pending}
          aria-disabled={action.pending}
          onClick={() =>
            void action.run(async () => {
              setSigningOutHere(true);
              let completed = false;
              try {
                const result = await session.logout();
                if (result.status === 'completed') {
                  completed = true;
                  completeSignOut(result.id);
                }
              } finally {
                if (!completed) setSigningOutHere(false);
              }
            })
          }
        >
          {action.pending ? 'Đang đăng xuất…' : 'Đăng xuất'}
        </button>
        {switching && <Link to="/">Hủy đổi tài khoản</Link>}
      </div>
    </div>
  );
}

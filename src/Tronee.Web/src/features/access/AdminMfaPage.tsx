import { useEffect, useRef, useState, type FormEvent } from 'react';
import { Link, useNavigate, useSearchParams } from 'react-router';
import { SessionRecovery } from '../identity/AccountPages';
import { IdentityError } from '../identity/identityApi';
import { useAccountSession } from '../identity/AccountSession';
import { createAccountRequest } from '../identity/accountRequest';
import {
  adminMfaErrorMessage,
  createAdminMfaApi,
  groupSecret,
  normalizeCode,
  safeReturnTo,
  type AdminMfaState,
} from './adminMfaApi';
import './access.css';

// The page of an Admin session that has not passed MFA. The API decides who may use
// it. The form stays mounted while the same session is being checked, so a renewal
// or a trip to the authenticator app keeps the key and the typed code. Both go when
// the session ends.
export function AdminMfaPage({
  keptPath,
}: {
  // The page that was open before sign-in, for a visit without a return address.
  readonly keptPath?: () => string | null;
}) {
  const { session, state } = useAccountSession();
  const active = state.kind === 'active' ? state.account : null;
  const [last, setLast] = useState(active);
  const checking =
    state.kind === 'loading' ||
    state.kind === 'checking' ||
    state.kind === 'error';
  const account =
    active ?? (checking && last && session.isOpen(last.session) ? last : null);
  if (last !== account) setLast(account);

  if (account?.profile.role === 'Admin')
    return (
      <AdminMfaFlow
        key={account.session}
        sessionId={account.session}
        keptPath={keptPath}
      />
    );
  return (
    <div className="access-flow">
      <h1>Xác thực hai lớp</h1>
      {account ? (
        <p>Trang này chỉ dành cho tài khoản quản trị.</p>
      ) : state.kind === 'guest' ? (
        <>
          <p>Hãy đăng nhập bằng tài khoản quản trị để tiếp tục.</p>
          <Link className="btn-primary" to="/dang-nhap">
            Đăng nhập
          </Link>
        </>
      ) : (
        <SessionRecovery />
      )}
    </div>
  );
}

function AdminMfaFlow({
  sessionId,
  keptPath,
}: {
  sessionId: number;
  keptPath: (() => string | null) | undefined;
}) {
  const { session } = useAccountSession();
  const navigate = useNavigate();
  const [search] = useSearchParams();
  const returnTo = safeReturnTo(search.get('returnTo'));
  const [api] = useState(() =>
    createAdminMfaApi(createAccountRequest(session, sessionId)),
  );
  const [secret, setSecret] = useState<string | null>(null);
  const [mfa, setMfa] = useState<AdminMfaState | null>(null);
  const [revision, setRevision] = useState(0);
  const [error, setError] = useState<unknown>(null);
  const [invalid, setInvalid] = useState(false);
  const [pending, setPending] = useState(false);
  const running = useRef(false);
  const codeField = useRef<HTMLInputElement>(null);
  const onPage = useRef(false);

  useEffect(() => {
    onPage.current = true;
    return () => {
      onPage.current = false;
    };
  }, []);

  useEffect(() => {
    const abort = new AbortController();
    api.read(abort.signal).then(
      (value) => {
        if (!abort.signal.aborted) setMfa(value);
      },
      (reason: unknown) => {
        if (!abort.signal.aborted) setError(reason);
      },
    );
    return () => abort.abort();
  }, [api, revision]);

  function reload() {
    setError(null);
    setInvalid(false);
    setSecret(null);
    setMfa(null);
    setRevision((value) => value + 1);
  }

  async function run(action: () => Promise<void>) {
    if (running.current) return;
    running.current = true;
    setPending(true);
    setError(null);
    setInvalid(false);
    try {
      await action();
    } catch (reason) {
      setError(reason);
      codeField.current?.select();
    } finally {
      running.current = false;
      setPending(false);
    }
  }

  // The menu and the next page need the new rights.
  async function finish() {
    await session.refreshWorkspaces(await session.whenActive(sessionId));
    const state = session.snapshot();
    if (
      state.kind !== 'active' ||
      state.account.session !== sessionId ||
      state.account.workspaces.requiresAdminMfa
    )
      throw new IdentityError(503, 'session_check_interrupted');
    const next = returnTo ?? keptPath?.();
    // Not after the Admin went to another page by themselves.
    if (next && onPage.current) void navigate(next, { replace: true });
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const code = normalizeCode(codeField.current?.value ?? '');
    if (!code) {
      setError(null);
      setInvalid(true);
      codeField.current?.focus();
      return;
    }
    void run(async () => {
      await (secret ? api.confirm(code) : api.verify(code));
      setSecret(null);
      setMfa({ status: 'Active', sessionVerified: true });
      await finish();
    });
  }

  const failure = invalid
    ? 'Hãy nhập đủ 6 chữ số trong ứng dụng xác thực.'
    : error
      ? adminMfaErrorMessage(error)
      : null;
  const alert = failure && (
    <p id="admin-mfa-error" role="alert">
      {failure}
    </p>
  );

  if (!mfa) {
    return (
      <div className="access-flow">
        <h1>Xác thực hai lớp</h1>
        {error ? (
          <>
            {alert}
            <button className="btn-primary" type="button" onClick={reload}>
              Tải lại trạng thái
            </button>
          </>
        ) : (
          <p role="status">Đang tải trạng thái…</p>
        )}
      </div>
    );
  }

  if (mfa.sessionVerified) {
    return (
      <div className="access-flow">
        <h1>Xác thực hai lớp</h1>
        <p role="status">Phiên này đã được xác thực.</p>
        {alert}
        {Boolean(returnTo || error) && (
          <button
            className="btn-primary"
            type="button"
            aria-disabled={pending}
            onClick={() => void run(finish)}
          >
            Tiếp tục
          </button>
        )}
      </div>
    );
  }

  if (!secret && mfa.status !== 'Active') {
    return (
      <div className="access-flow">
        <h1>Bật xác thực hai lớp</h1>
        <p>
          Tài khoản quản trị cần mã từ ứng dụng xác thực trên điện thoại. Mở ứng
          dụng của bạn, rồi tạo khóa thiết lập.
        </p>
        {mfa.status === 'Pending' && (
          <p>Lần thiết lập trước chưa xong. Khóa mới sẽ thay khóa cũ.</p>
        )}
        {alert}
        <button
          className="btn-primary"
          type="button"
          aria-disabled={pending}
          onClick={() =>
            void run(async () => {
              setSecret(await api.begin());
              setMfa({ status: 'Pending', sessionVerified: false });
            })
          }
        >
          {pending ? 'Đang tạo khóa…' : 'Tạo khóa thiết lập'}
        </button>
        {error !== null && (
          <button type="button" onClick={reload}>
            Tải lại trạng thái
          </button>
        )}
      </div>
    );
  }

  return (
    <div className="access-flow">
      <h1>{secret ? 'Bật xác thực hai lớp' : 'Nhập mã xác thực'}</h1>
      {secret && (
        <section className="access-secret" aria-labelledby="admin-mfa-key">
          <h2 id="admin-mfa-key">Khóa thiết lập</h2>
          <code translate="no">{groupSecret(secret)}</code>
          <p>
            Trong ứng dụng xác thực, chọn nhập khóa thủ công và loại mã theo
            thời gian. Khóa chỉ hiện một lần, không chia sẻ cho người khác.
          </p>
        </section>
      )}
      <form
        className="access-form"
        noValidate
        onSubmit={submit}
        aria-busy={pending}
      >
        <label htmlFor="admin-mfa-code">
          Mã 6 chữ số
          <input
            ref={codeField}
            id="admin-mfa-code"
            name="code"
            type="text"
            inputMode="numeric"
            autoComplete="one-time-code"
            maxLength={9}
            required
            aria-invalid={failure ? true : undefined}
            aria-describedby={failure ? 'admin-mfa-error' : undefined}
          />
        </label>
        {alert}
        <button className="btn-primary" type="submit" aria-disabled={pending}>
          {pending
            ? 'Đang kiểm tra mã…'
            : secret
              ? 'Bật xác thực'
              : 'Xác thực phiên'}
        </button>
      </form>
      {!secret && (
        <p>
          Mất thiết bị xác thực? Hãy liên hệ người vận hành máy chủ để đặt lại.
        </p>
      )}
      {error !== null && (
        <button type="button" onClick={reload}>
          Tải lại trạng thái
        </button>
      )}
    </div>
  );
}

import { useEffect, useRef, useState } from 'react';
import { Link, useLocation, useNavigate } from 'react-router';
import { describeViewState } from '../design/viewState';
import {
  beginNoticeNavigation,
  cancelNoticeNavigation,
  contractIdFrom,
  createNoticeNavigation,
  destinationStatus,
  noticeNavigationLabel,
  openedNoticeId,
  retainPendingNotice,
  showNoticeStatus,
} from './noticeNavigation';
import {
  focusAfterWorkspaceSwitch,
  noticeContextLabel,
  noticeFilterLabels,
  noticeMetadataLabel,
  noticeRowActions,
  projectNoticeCenter,
  reconcileNoticeOpen,
  switchWorkspaceFromNotice,
  type AccountNotice,
  type CustomerWorkspace,
} from './noticeCenter';
import type { AccountWorkspace } from './workspacePreference';
import { resumeNavigationIntent, safeNavigationPath } from './navigationIntent';
import {
  SafeHomeLink,
  shellScope,
  useWebShell,
  type ContractRead,
  type NoticeClient,
} from './WebShell';

const filters = ['all', 'tenant', 'landlord'] as const;

function AuthenticationPrompt({
  switchAccount = false,
}: {
  switchAccount?: boolean;
}) {
  const { client, auth } = useWebShell();
  if (!client && auth?.recovery) return auth.recovery;
  return (
    <>
      <p role="status" aria-label="Trạng thái xác thực">
        {switchAccount
          ? 'Hãy dùng tài khoản có quyền mở liên kết này.'
          : noticeNavigationLabel('sign-in')}
      </p>
      {auth && (
        <button
          type="button"
          onClick={() => (switchAccount ? auth.switchAccount() : auth.signIn())}
        >
          {switchAccount ? 'Đổi tài khoản' : 'Đăng nhập'}
        </button>
      )}
    </>
  );
}

function Inbox({
  client,
  workspace,
}: {
  client: NoticeClient;
  workspace: CustomerWorkspace;
}) {
  const {
    navigation,
    intent,
    pendingNoticeRef,
    noticeReadRevision,
    changeWorkspace,
  } = useWebShell();
  const navigate = useNavigate();
  const [state, setState] = useState(() =>
    createNoticeNavigation({
      kind: 'active',
      accountId: client.accountId,
      workspace,
    }),
  );
  const [items, setItems] = useState<readonly AccountNotice[] | null>(null);
  const [failed, setFailed] = useState(false);
  const [refreshFailed, setRefreshFailed] = useState(false);
  const [reload, setReload] = useState(0);
  const [filter, setFilter] = useState<(typeof filters)[number]>('all');
  const current = useRef<AbortController | null>(null);
  const allowed = navigation.workspaces.map(({ id }) => id);
  const allowedCustomers = allowed.filter(
    (id) => id === 'tenant' || id === 'landlord',
  );

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    client
      .inbox(signal)
      .then((rows) => {
        if (!signal.aborted) {
          setItems(rows);
          setFailed(false);
          setRefreshFailed(false);
        }
      })
      .catch(() => {
        if (!signal.aborted) setFailed(true);
      });
    return () => controller.abort();
  }, [client, noticeReadRevision, reload]);

  useEffect(() => () => current.current?.abort(), [client]);

  async function openPage(id: string) {
    if (!client.open) return;
    pendingNoticeRef.current = null;
    current.current?.abort();
    const controller = new AbortController();
    current.current = controller;
    const { signal } = controller;
    setRefreshFailed(false);
    setState((now) => showNoticeStatus(now, 'checking'));
    const result = await client
      .open(id, signal)
      .catch(() => ({ kind: 'retry' }) as const);
    if (signal.aborted) return;
    if (result.kind === 'open' && changeWorkspace(result.workspace, false)) {
      void navigate(result.path, { state: { openedNotice: id } });
      return;
    }
    const status = result.kind === 'open' ? 'blocked' : result.kind;
    setState((now) => showNoticeStatus(now, status));
  }

  async function open(id: string) {
    if (!state.scope || !items || !client.contract) return;
    pendingNoticeRef.current = null;
    current.current?.abort();
    setRefreshFailed(false);
    const pending = beginNoticeNavigation(
      state,
      { scope: state.scope, items },
      id,
    );
    setState(pending);
    const { check } = pending;
    if (!check) return;

    const controller = new AbortController();
    current.current = controller;
    const { signal } = controller;
    const result = await client
      .contract(check.contractId, signal)
      .catch(() => ({ kind: 'failed' }) as const);
    if (signal.aborted) return;
    const fresh =
      result.kind === 'signed-out'
        ? null
        : await client.inbox(signal).catch(() => null);
    if (signal.aborted) return;
    const scope = check.scope;
    const next = reconcileNoticeOpen(
      pending,
      items,
      fresh,
      { ...result, check, scope },
      allowedCustomers,
    );
    if (result.kind === 'signed-out')
      intent.remember('/thong-bao', client.accountId);
    if (next.destination) {
      if (changeWorkspace(next.destination.workspace, false)) {
        setState(next.state);
        setItems(next.items);
        setRefreshFailed(false);
        const navigationId = crypto.randomUUID();
        pendingNoticeRef.current = {
          ...next.destination,
          noticeId: check.noticeId,
          navigationId,
        };
        void navigate('/hop-dong/' + next.destination.contractId, {
          state: { noticeOpen: navigationId },
        });
        return;
      }
      setState({
        ...next.state,
        view: {
          status: 'blocked',
          label: noticeNavigationLabel('blocked'),
          noticeVisible: true,
        },
      });
      setItems(next.items);
      setRefreshFailed(false);
      return;
    }
    setState(next.state);
    setItems(next.items);
    setRefreshFailed(next.refreshFailed);
  }

  function retryInbox() {
    setFailed(false);
    setRefreshFailed(false);
    setState((currentState) => cancelNoticeNavigation(currentState));
    setReload((value) => value + 1);
  }

  if (!state.scope) return <AuthenticationPrompt />;
  if (!items && (failed || state.view.status !== 'idle')) {
    return (
      <>
        <p role="alert">Chưa tải được thông báo.</p>
        <button type="button" onClick={retryInbox}>
          Thử lại
        </button>
      </>
    );
  }
  if (!items)
    return (
      <p role="status" aria-label="Trạng thái thông báo">
        {describeViewState('loading').label}
      </p>
    );

  const center = projectNoticeCenter(items, filter);
  const hasRetryError =
    failed ||
    refreshFailed ||
    state.view.status === 'retry' ||
    state.view.status === 'offline';
  return (
    <>
      <p>{center.unread.all} thông báo chưa đọc</p>
      <div role="group" aria-label="Lọc thông báo">
        {filters.map((id) => (
          <button
            key={id}
            type="button"
            aria-pressed={filter === id}
            onClick={() => setFilter(id)}
          >
            {noticeFilterLabels[id]} ({center.unread[id]})
          </button>
        ))}
      </div>
      {items.length === 0 ? (
        <p role="status" aria-label="Trạng thái thông báo">
          Bạn chưa có thông báo.
        </p>
      ) : center.items.length === 0 ? (
        <>
          <p role="status" aria-label="Trạng thái thông báo">
            Không có thông báo trong mục {noticeFilterLabels[filter]}.
          </p>
          <button type="button" onClick={() => setFilter('all')}>
            Xem tất cả
          </button>
        </>
      ) : (
        <ul className="notices" aria-busy={state.view.status === 'checking'}>
          {center.items.map((item) => {
            const isRental = item.context === 'rental';
            const actions = noticeRowActions(
              item,
              allowedCustomers,
              Boolean(isRental ? client.open : client.contract),
            );
            const openLabel = item.title.trim() || noticeContextLabel(item);
            return (
              <li key={item.id}>
                <span>{noticeMetadataLabel(item)}</span>
                <p>
                  <strong>{item.title}</strong>
                </p>
                {item.body && <p>{item.body}</p>}
                {actions.blockedNote && <p>{actions.blockedNote}</p>}
                {actions.switchToLandlord && (
                  <button
                    type="button"
                    onClick={() =>
                      switchWorkspaceFromNotice(
                        item,
                        allowedCustomers,
                        changeWorkspace,
                      )
                    }
                  >
                    {actions.switchToLandlord}
                  </button>
                )}
                {actions.openResult && (
                  <button
                    type="button"
                    onClick={() =>
                      void (isRental ? openPage(item.id) : open(item.id))
                    }
                    aria-label={'Mở thông báo ' + openLabel}
                  >
                    Mở thông báo
                  </button>
                )}
              </li>
            );
          })}
        </ul>
      )}
      {hasRetryError ? (
        <>
          <p role="alert">
            {state.view.status === 'idle'
              ? 'Chưa làm mới được thông báo. Vui lòng thử lại.'
              : state.view.label}
          </p>
          <button type="button" onClick={retryInbox}>
            Thử lại
          </button>
        </>
      ) : (
        items.length > 0 &&
        center.items.length > 0 && (
          <p role="status" aria-label="Trạng thái thông báo">
            {state.view.status === 'idle' ? '' : state.view.label}
          </p>
        )
      )}
    </>
  );
}

type ContractView =
  | {
      readonly status:
        | 'expired'
        | 'blocked'
        | 'unavailable'
        | 'deleted'
        | 'offline'
        | 'retry'
        | 'sign-in'
        | 'unverified';
    }
  | {
      readonly status: 'ready';
      readonly record: Extract<ContractRead, { kind: 'authorized' }>;
    };

function ContractPage({
  client,
  readContract,
  id,
  workspace,
  retained,
}: {
  client: NoticeClient;
  readContract: NonNullable<NoticeClient['contract']>;
  id: string;
  workspace: string | null;
  retained: boolean;
}) {
  const { auth, changeWorkspace, pendingNoticeRef, intent, markOpenedRead } =
    useWebShell();
  const location = useLocation();
  const openId: unknown = location.state?.noticeOpen;
  const [response, setResponse] = useState<{
    readonly client: NoticeClient;
    readonly id: string;
    readonly view: ContractView;
  } | null>(null);
  const result =
    response?.client === client && response.id === id ? response.view : null;
  const path = '/hop-dong/' + id;

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    const setResult = (view: ContractView) => setResponse({ client, id, view });
    readContract(id, signal)
      .catch(() => ({ kind: 'failed' }) as const)
      .then((record) => {
        if (signal.aborted) return;
        if (retained) {
          const entry = intent.read();
          if (entry.status !== 'pending' || entry.intent.path !== path) {
            pendingNoticeRef.current = null;
            setResult({ status: 'expired' });
            return;
          }
        }
        if (
          record.kind !== 'authorized' ||
          contractIdFrom(record.contractId) !== id
        ) {
          if (record.kind === 'signed-out')
            intent.remember(
              path,
              pendingNoticeRef.current ? client.accountId : undefined,
            );
          const nextStatus =
            record.kind === 'authorized'
              ? 'unverified'
              : destinationStatus(record.kind);
          pendingNoticeRef.current = retainPendingNotice(
            pendingNoticeRef.current,
            nextStatus,
          );
          setResult({ status: nextStatus });
          return;
        }
        if (record.workspace !== workspace) {
          if (!changeWorkspace(record.workspace, false)) {
            pendingNoticeRef.current = null;
            setResult({ status: 'blocked' });
          }
          return;
        }
        setResult({ status: 'ready', record });
      });
    return () => controller.abort();
  }, [
    client,
    readContract,
    id,
    path,
    workspace,
    changeWorkspace,
    pendingNoticeRef,
    intent,
    retained,
  ]);

  useEffect(() => {
    if (result?.status !== 'ready') return;
    if (retained) intent.clear();
    const noticeId = openedNoticeId(
      pendingNoticeRef.current,
      openId,
      result.record,
    );
    pendingNoticeRef.current = null;
    if (noticeId) void markOpenedRead(noticeId);
  }, [intent, markOpenedRead, openId, pendingNoticeRef, retained, result]);

  if (!result)
    return (
      <p role="status" aria-label="Trạng thái hợp đồng">
        {describeViewState('loading').label}
      </p>
    );
  if (result.status === 'ready') return <h2>{result.record.title}</h2>;
  if (result.status === 'sign-in') return <AuthenticationPrompt />;
  const canSwitch =
    result.status === 'blocked' || result.status === 'unavailable';
  return (
    <>
      <p role="status" aria-label="Trạng thái hợp đồng">
        {noticeNavigationLabel(result.status)}
      </p>
      {(result.status === 'retry' || result.status === 'offline') && (
        <Link
          to={path}
          state={
            typeof openId === 'string' ? { noticeOpen: openId } : undefined
          }
        >
          Thử lại
        </Link>
      )}
      {canSwitch && auth && (
        <button
          type="button"
          onClick={() => {
            intent.remember(path);
            auth.switchAccount();
          }}
        >
          Đổi tài khoản
        </button>
      )}
    </>
  );
}

type Gate =
  | {
      readonly status:
        'loading' | 'sign-in' | 'switch-account' | 'expired' | 'unsupported';
    }
  | {
      readonly status: 'ready';
      readonly retained: boolean;
      readonly path: string;
    };

function ProtectedNoticePage({ contract }: { contract: boolean }) {
  const { client, auth, navigation, intent } = useWebShell();
  // While the session is being checked, it is not known yet whether to sign in.
  const mustSignIn = !client && (!auth?.recovery || auth.ended === true);
  const { pathname, search, hash } = useLocation();
  const [gate, setGate] = useState<Gate>({ status: 'loading' });

  useEffect(() => {
    let active = true;
    void Promise.resolve().then(() => {
      if (!active) return;
      const path = safeNavigationPath(pathname + search + hash);
      if (!path) {
        setGate({ status: 'unsupported' });
        return;
      }
      const entry = intent.read(path);
      if (entry.status === 'expired') {
        setGate({ status: 'expired' });
        return;
      }
      if (!client) {
        if (mustSignIn) intent.remember(path);
        setGate({ status: 'sign-in' });
        return;
      }
      const retained = entry.status === 'pending' && entry.intent.path === path;
      if (
        retained &&
        resumeNavigationIntent(entry, client.accountId).status ===
          'switch-account'
      ) {
        setGate({ status: 'switch-account' });
        return;
      }
      setGate({ status: 'ready', retained, path });
      // ContractPage clears it after it has read the contract.
      if (retained && !(contract && client.contract)) intent.clear();
    });
    return () => {
      active = false;
    };
  }, [client, contract, hash, intent, mustSignIn, pathname, search]);

  const workspace = navigation.workspace;
  const headingRef = useRef<HTMLHeadingElement | null>(null);
  const previousWorkspaceRef = useRef<AccountWorkspace | null>(
    workspace === 'public' ? null : workspace,
  );
  const [workspaceNotice, setWorkspaceNotice] = useState<string | null>(null);

  useEffect(() => {
    const nextWorkspace: AccountWorkspace | null =
      workspace === 'public' ? null : workspace;
    const previous = previousWorkspaceRef.current;
    previousWorkspaceRef.current = nextWorkspace;
    const announcement = focusAfterWorkspaceSwitch(
      headingRef.current,
      previous,
      nextWorkspace,
    );
    if (!announcement) return;
    let active = true;
    void Promise.resolve().then(() => {
      if (active) setWorkspaceNotice(announcement);
    });
    return () => {
      active = false;
    };
  }, [workspace]);

  const id =
    contract && gate.status === 'ready'
      ? gate.path.slice('/hop-dong/'.length)
      : null;
  const workspaceKey = JSON.stringify([
    workspace,
    navigation.workspaces.map(({ id }) => id),
  ]);
  return (
    <>
      <h1 ref={headingRef} tabIndex={-1}>
        {contract ? 'Hợp đồng' : 'Thông báo'}
      </h1>
      <p role="status" aria-label="Trạng thái không gian làm việc">
        {workspaceNotice ?? ''}
      </p>
      {gate.status === 'loading' ? (
        <p role="status" aria-label="Trạng thái tải trang">
          {describeViewState('loading').label}
        </p>
      ) : gate.status === 'sign-in' || gate.status === 'switch-account' ? (
        <AuthenticationPrompt
          switchAccount={gate.status === 'switch-account'}
        />
      ) : gate.status !== 'ready' ? (
        <p role="status" aria-label="Trạng thái tải trang">
          {noticeNavigationLabel(gate.status)}
        </p>
      ) : client && id && !client.contract ? (
        <p role="status" aria-label="Trạng thái hợp đồng">
          Xem hợp đồng trên Web chưa khả dụng. Hợp đồng của bạn không thay đổi.
        </p>
      ) : client?.contract && id ? (
        <ContractPage
          key={workspaceKey}
          client={client}
          readContract={client.contract}
          id={id}
          workspace={workspace}
          retained={gate.retained}
        />
      ) : client && (workspace === 'tenant' || workspace === 'landlord') ? (
        <Inbox key={workspaceKey} client={client} workspace={workspace} />
      ) : (
        <p role="status" aria-label="Trạng thái thông báo">
          {noticeNavigationLabel('blocked')}
        </p>
      )}
      {contract && gate.status === 'ready' && (
        <Link to="/thong-bao">Về thông báo</Link>
      )}
      <SafeHomeLink />
    </>
  );
}

export function NoticePage({ contract }: { contract: boolean }) {
  const { key } = useLocation();
  const { client } = useWebShell();
  return (
    <ProtectedNoticePage key={key + shellScope(client)} contract={contract} />
  );
}

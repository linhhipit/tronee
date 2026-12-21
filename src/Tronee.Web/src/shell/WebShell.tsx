import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useMemo,
  useRef,
  useState,
  type ReactNode,
} from 'react';
import { Link, useLocation, useNavigate } from 'react-router';
import {
  buildShellNavigation,
  type ShellNavigation,
  type ShellSession,
} from './navigation';
import {
  createNavigationIntentStore,
  resumeNavigationIntent,
  type NavigationIntentStore,
} from './navigationIntent';
import type { AccountNotice, CustomerWorkspace } from './noticeCenter';
import {
  noticeNavigationLabel,
  type ContractCheckResult,
  type PendingNotice,
} from './noticeNavigation';
import {
  createWorkspaceStorage,
  resolveWorkspace,
  selectWorkspace,
  type AccountWorkspace,
} from './workspacePreference';

export type ContractRead =
  | {
      readonly kind: 'authorized';
      readonly contractId: string;
      readonly workspace: CustomerWorkspace;
      readonly title: string;
    }
  | { readonly kind: Exclude<ContractCheckResult['kind'], 'authorized'> };

// The session owner rotates sessionKey on every login, including A → A.
// Use fresh recipient-authorized inbox reads and resource-authorized contract reads.
export type NoticeClient = {
  readonly sessionKey: string;
  readonly accountId: string;
  readonly session?: Exclude<ShellSession, { kind: 'guest' }>;
  readonly workspace?: CustomerWorkspace;
  inbox(signal: AbortSignal): Promise<readonly AccountNotice[]>;
  contract(id: string, signal: AbortSignal): Promise<ContractRead>;
  markRead(id: string, signal: AbortSignal): Promise<void>;
};

export type ShellAuthentication = {
  signIn(): void;
  switchAccount(): void;
};

type ShellContext = {
  readonly client: NoticeClient | null;
  readonly auth: ShellAuthentication | undefined;
  readonly navigation: ShellNavigation;
  readonly intent: NavigationIntentStore;
  readonly pendingNoticeRef: { current: PendingNotice | null };
  readonly noticeReadRevision: number;
  changeWorkspace(workspace: AccountWorkspace, explicit: boolean): boolean;
  openLandlordApproval(noticeId: string): void;
  markOpenedRead(noticeId: string): Promise<void>;
};

const Shell = createContext<ShellContext | null>(null);

function browserStorage(
  key: 'localStorage' | 'sessionStorage',
): Storage | null {
  try {
    return window[key];
  } catch {
    return null;
  }
}

function sessionProjection(client: NoticeClient | null): ShellSession {
  if (!client) return { kind: 'guest' };
  if (client.session) return client.session;
  return {
    kind: 'customer',
    capabilities: client.workspace === 'landlord' ? ['LANDLORD'] : ['TENANT'],
    destinations: {
      tenant: ['notifications'],
      landlord: ['notifications'],
    },
  };
}

function SessionScope({
  client,
  auth,
  intent,
  children,
}: {
  client: NoticeClient | null;
  auth: ShellAuthentication | undefined;
  intent: NavigationIntentStore;
  children: ReactNode;
}) {
  const projection = useMemo(() => sessionProjection(client), [client]);
  const [storage] = useState(() =>
    createWorkspaceStorage(browserStorage('localStorage')),
  );
  const [active, setActive] = useState(() =>
    client ? resolveWorkspace(projection, client.accountId, storage) : null,
  );
  const pendingNoticeRef = useRef<PendingNotice | null>(null);
  const [noticeReadRevision, setNoticeReadRevision] = useState(0);
  const readsRef = useRef(new Map<string, AbortController>());
  const [approval, setApproval] = useState<{
    readonly noticeId: string;
  } | null>(null);
  const fallback = buildShellNavigation(projection);
  const selected = client
    ? resolveWorkspace(
        projection,
        client.accountId,
        storage,
        active ?? undefined,
      )
    : null;
  if (active !== selected && projection.kind !== 'unknown') setActive(selected);
  const navigation = selected
    ? buildShellNavigation(projection, selected)
    : fallback;
  const changeWorkspace = useCallback(
    (workspace: AccountWorkspace, explicit: boolean) => {
      if (
        !client ||
        buildShellNavigation(projection, workspace).workspace !== workspace
      )
        return false;
      if (explicit) {
        selectWorkspace(projection, client.accountId, storage, workspace);
        pendingNoticeRef.current = null;
      }
      setActive(workspace);
      return true;
    },
    [client, projection, storage],
  );

  function openLandlordApproval(noticeId: string) {
    if (changeWorkspace('landlord', true)) setApproval({ noticeId });
  }

  useEffect(() => {
    const reads = readsRef.current;
    return () => {
      for (const controller of reads.values()) controller.abort();
      reads.clear();
    };
  }, [client]);

  const markOpenedRead = useCallback(
    async (noticeId: string) => {
      const reads = readsRef.current;
      if (!client || reads.has(noticeId)) return;
      const controller = new AbortController();
      reads.set(noticeId, controller);
      try {
        await client.markRead(noticeId, controller.signal);
        if (!controller.signal.aborted)
          setNoticeReadRevision((value) => value + 1);
      } catch {
        // A subsequent open can retry the idempotent write.
      } finally {
        if (reads.get(noticeId) === controller) reads.delete(noticeId);
      }
    },
    [client],
  );

  useEffect(() => {
    if (selected !== 'landlord' || !approval) return;
    let active = true;
    void Promise.resolve().then(async () => {
      if (!active) return;
      await markOpenedRead(approval.noticeId);
      if (active)
        setApproval((current) => (current === approval ? null : current));
    });
    return () => {
      active = false;
    };
  }, [selected, approval, markOpenedRead]);

  return (
    <Shell.Provider
      value={{
        client,
        auth,
        navigation,
        intent,
        changeWorkspace,
        pendingNoticeRef,
        noticeReadRevision,
        openLandlordApproval,
        markOpenedRead,
      }}
    >
      {children}
    </Shell.Provider>
  );
}

export function WebShellProvider({
  client,
  auth,
  children,
}: {
  client: NoticeClient | null;
  auth: ShellAuthentication | undefined;
  children: ReactNode;
}) {
  const [intent] = useState(() =>
    createNavigationIntentStore(browserStorage('sessionStorage')),
  );
  return (
    <SessionScope
      key={JSON.stringify([client?.accountId, client?.sessionKey])}
      client={client}
      auth={auth}
      intent={intent}
    >
      {children}
    </SessionScope>
  );
}

export function useWebShell() {
  const value = useContext(Shell);
  if (!value) throw new Error('Missing Web shell provider.');
  return value;
}

export function WorkspaceNavigation() {
  const { navigation, changeWorkspace } = useWebShell();
  const navigate = useNavigate();
  const { pathname } = useLocation();
  return (
    <>
      {navigation.workspaces.length > 1 &&
        navigation.workspaces.map(({ id, label }) =>
          id === 'public' ? null : (
            <button
              key={id}
              type="button"
              aria-pressed={id === navigation.workspace}
              onClick={() => {
                if (
                  changeWorkspace(id, true) &&
                  pathname.startsWith('/hop-dong/')
                ) {
                  void navigate('/');
                }
              }}
            >
              {label}
            </button>
          ),
        )}
      {navigation.workspace === 'admin' && (
        <ul aria-label="Mục quản trị">
          {navigation.items.map(({ id, label }) => (
            <li key={id}>{label}</li>
          ))}
        </ul>
      )}
    </>
  );
}

export function ResumeNavigation() {
  const { client, auth, intent } = useWebShell();
  const { pathname } = useLocation();
  const navigate = useNavigate();
  const attempted = useRef(false);
  const [blocked, setBlocked] = useState<'expired' | 'switch-account' | null>(
    null,
  );

  useEffect(() => {
    if (!client || attempted.current) return;
    let active = true;
    void Promise.resolve().then(() => {
      if (!active) return;
      attempted.current = true;
      if (pathname !== '/') return;
      const result = resumeNavigationIntent(intent.read(), client.accountId);
      if (result.status === 'checking')
        void navigate(result.path, { replace: true });
      if (result.status === 'switch-account' || result.status === 'expired')
        setBlocked(result.status);
    });
    return () => {
      active = false;
    };
  }, [client, pathname, intent, navigate]);

  if (!blocked || pathname !== '/') return null;
  return (
    <>
      <p role="status">
        {blocked === 'expired'
          ? noticeNavigationLabel('expired')
          : 'Hãy dùng tài khoản có quyền mở liên kết này.'}
      </p>
      {blocked === 'switch-account' && auth && (
        <button type="button" onClick={() => auth.switchAccount()}>
          Đổi tài khoản
        </button>
      )}
      <button
        type="button"
        onClick={() => {
          intent.clear();
          setBlocked(null);
        }}
      >
        Bỏ qua liên kết
      </button>
    </>
  );
}

export function SafeHomeLink() {
  const { intent } = useWebShell();
  return (
    <Link to="/" onClick={() => intent.clear()}>
      Về trang chủ
    </Link>
  );
}

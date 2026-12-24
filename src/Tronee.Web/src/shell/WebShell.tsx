import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type ReactNode,
} from 'react';
import { Link, NavLink, Outlet, useLocation, useNavigate } from 'react-router';
import {
  buildShellNavigation,
  signInPath,
  type DestinationPaths,
  type ShellNavigation,
  type ShellSession,
} from './navigation';
import {
  accountPagePath,
  createNavigationIntentStore,
  resumeNavigationIntent,
  type NavigationIntentStore,
} from './navigationIntent';
import type {
  AccountNotice,
  CustomerWorkspace,
  NoticeDestination,
} from './noticeCenter';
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
// Without contract(), the contract screen says that it is not available yet.
export type NoticeClient = {
  readonly sessionKey: string;
  readonly accountId: string;
  readonly displayName?: string;
  readonly session?: Exclude<ShellSession, { kind: 'guest' }>;
  readonly workspace?: CustomerWorkspace;
  inbox(signal: AbortSignal): Promise<readonly AccountNotice[]>;
  contract?(id: string, signal: AbortSignal): Promise<ContractRead>;
  // Gives the page of a notice about a rental request.
  open?(id: string, signal: AbortSignal): Promise<NoticeDestination>;
  markRead?(id: string, signal: AbortSignal): Promise<void>;
};

export type ShellAuthentication = {
  signIn(): void;
  switchAccount(): void;
  // Shown in place of protected content while no account can be on screen:
  // the session is being checked, has ended, or could not be checked. With a
  // client, the same session is being checked and SessionCover hides its pages.
  readonly recovery?: ReactNode;
  // The session is over, so the page has to be opened again after signing in.
  readonly ended?: boolean;
};

type ShellContext = {
  readonly client: NoticeClient | null;
  readonly auth: ShellAuthentication | undefined;
  readonly navigation: ShellNavigation;
  readonly paths: DestinationPaths;
  readonly intent: NavigationIntentStore;
  readonly pendingNoticeRef: { current: PendingNotice | null };
  readonly noticeReadRevision: number;
  changeWorkspace(workspace: AccountWorkspace, explicit: boolean): boolean;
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

function sessionProjection(
  client: NoticeClient | null,
  unsettled: boolean,
): ShellSession {
  if (!client) return { kind: unsettled ? 'unknown' : 'guest' };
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

// Changes with the account and with every login. Pages use it as a key.
export function shellScope(client: NoticeClient | null) {
  return JSON.stringify([client?.accountId, client?.sessionKey]);
}

export function WebShellProvider({
  client,
  auth,
  paths = {},
  children,
}: {
  client: NoticeClient | null;
  auth: ShellAuthentication | undefined;
  paths?: DestinationPaths;
  children: ReactNode;
}) {
  const [intent] = useState(() =>
    createNavigationIntentStore(browserStorage('sessionStorage')),
  );
  const unsettled = Boolean(auth?.recovery) && !auth?.ended;
  const projection = useMemo(
    () => sessionProjection(client, unsettled),
    [client, unsettled],
  );
  const [storage] = useState(() =>
    createWorkspaceStorage(browserStorage('localStorage')),
  );
  // Each session starts from the stored choice of its account. The pages below
  // stay mounted: a sign-in or sign-out page still has to finish its own step.
  const scope = shellScope(client);
  const [choice, setChoice] = useState<{
    readonly scope: string;
    readonly workspace: AccountWorkspace | null;
  }>({ scope, workspace: null });
  const active = choice.scope === scope ? choice.workspace : null;
  const pendingNoticeRef = useRef<PendingNotice | null>(null);
  const [noticeReadRevision, setNoticeReadRevision] = useState(0);
  const readsRef = useRef(new Map<string, AbortController>());
  const fallback = buildShellNavigation(projection);
  const selected = client
    ? resolveWorkspace(
        projection,
        client.accountId,
        storage,
        active ?? undefined,
      )
    : null;
  // Without an account, the last choice waits for the check of the same session.
  if (client && (choice.scope !== scope || active !== selected))
    setChoice({ scope, workspace: selected });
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
      setChoice({ scope, workspace });
      return true;
    },
    [client, projection, scope, storage, setChoice],
  );

  useEffect(
    () => () => {
      pendingNoticeRef.current = null;
    },
    [scope],
  );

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
      if (!client?.markRead || reads.has(noticeId)) return;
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
    [client, setNoticeReadRevision],
  );

  return (
    <Shell.Provider
      value={{
        client,
        auth,
        navigation,
        paths,
        intent,
        changeWorkspace,
        pendingNoticeRef,
        noticeReadRevision,
        markOpenedRead,
      }}
    >
      {children}
    </Shell.Provider>
  );
}

// A page calls this once its record is on screen, so that a page that failed to
// load leaves its notice unread.
export function useOpenedNotice(ready: boolean) {
  const { markOpenedRead } = useWebShell();
  const noticeId: unknown = useLocation().state?.openedNotice;
  useEffect(() => {
    if (ready && typeof noticeId === 'string') void markOpenedRead(noticeId);
  }, [ready, noticeId, markOpenedRead]);
}

export function useWebShell() {
  const value = useContext(Shell);
  if (!value) throw new Error('Missing Web shell provider.');
  return value;
}

// Hides the pages of an account while its session is being checked. They stay
// mounted, so their requests, input and focus survive a token renewal. A page that
// needs a sign-in first opens again after it.
export function SessionCover() {
  const { client, auth, intent } = useWebShell();
  const { pathname } = useLocation();
  const signedIn = client !== null;
  // Not while the session is being checked: it may still be there.
  const mustSignIn = !signedIn && (!auth?.recovery || auth.ended === true);
  // The notice pages keep their own way back.
  useEffect(() => {
    const path = accountPagePath(pathname);
    if (!path) return;
    if (mustSignIn) intent.remember(path);
    if (!signedIn) return;
    const kept = intent.read(path);
    if (kept.status === 'pending' && kept.intent.path === path) intent.clear();
  }, [intent, mustSignIn, pathname, signedIn]);
  const recovery = client ? auth?.recovery : null;
  const covered = Boolean(recovery);
  const focused = useRef<HTMLElement | null>(null);
  useLayoutEffect(() => {
    if (!covered) return;
    focused.current = document.activeElement as HTMLElement | null;
    return () => {
      const { activeElement } = document;
      // The browser moves the focus off a hidden element. Give it back.
      if (!activeElement || activeElement === document.body)
        focused.current?.focus();
      focused.current = null;
    };
  }, [covered]);
  return (
    <>
      {recovery}
      <div className="session-cover" hidden={covered}>
        <Outlet />
      </div>
    </>
  );
}

export function WorkspaceNavigation() {
  const { navigation, paths, changeWorkspace } = useWebShell();
  const navigate = useNavigate();
  const { pathname } = useLocation();
  const adminLinks =
    navigation.workspace === 'admin'
      ? navigation.items.flatMap(({ id, label }) => {
          const path = paths[id];
          return path ? [{ id, label, path }] : [];
        })
      : [];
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
      {adminLinks.length > 0 && (
        <ul aria-label="Mục quản trị">
          {adminLinks.map(({ id, label, path }) => (
            <li key={id}>
              <NavLink to={path}>{label}</NavLink>
            </li>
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
    // Signing in happens on its own page and then leads to the home page.
    if (!client || attempted.current || pathname === signInPath) return;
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
  const { intent, pendingNoticeRef } = useWebShell();
  return (
    <Link
      to="/"
      onClick={() => {
        pendingNoticeRef.current = null;
        intent.clear();
      }}
    >
      Về trang chủ
    </Link>
  );
}

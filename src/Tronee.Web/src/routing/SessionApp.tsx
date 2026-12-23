import { useMemo } from 'react';
import { App, router } from '../App';
import { SessionRecovery } from '../features/identity/AccountPages';
import { createAccountRequest } from '../features/identity/accountRequest';
import {
  AccountSessionProvider,
  useAccountSession,
} from '../features/identity/AccountSession';
import {
  announcesNewRights,
  readNoticeInbox,
} from '../features/notifications/noticeInbox';
import {
  sessionFromAccess,
  signInPath,
  switchAccountPath,
} from '../shell/navigation';
import type { NoticeClient } from '../shell/WebShell';
import { featurePaths } from './features';

function ConnectedApp() {
  const { session, state } = useAccountSession();
  const account = state.kind === 'active' ? state.account : null;
  const sessionId = account?.session;
  const accountId = account?.profile.id;
  const displayName = account?.profile.displayName;
  const rights = account ? JSON.stringify(account.workspaces) : null;
  // The same client serves a session across token renewals.
  const client = useMemo<NoticeClient | null>(() => {
    if (sessionId === undefined || !accountId || !rights) return null;
    const access: Parameters<typeof sessionFromAccess>[0] = JSON.parse(rights);
    const request = createAccountRequest(session, sessionId);
    return {
      sessionKey: String(sessionId),
      accountId,
      ...(displayName ? { displayName } : {}),
      session: sessionFromAccess(access, featurePaths),
      async inbox(signal) {
        const notices = await readNoticeInbox(request, signal);
        const current = session.snapshot();
        if (
          current.kind === 'active' &&
          current.account.session === sessionId &&
          announcesNewRights(notices, access.allowedWorkspaces)
        ) {
          // The periodic check covers a failure.
          void session.refreshWorkspaces(current.account.key).catch(() => {});
        }
        return notices;
      },
    };
  }, [session, sessionId, accountId, displayName, rights]);
  const settled = state.kind === 'active' || state.kind === 'guest';
  const ended = state.kind === 'expired';
  const auth = useMemo(
    () => ({
      signIn: () => void router.navigate(signInPath),
      switchAccount: () => void router.navigate(switchAccountPath),
      recovery: settled ? null : (
        <div className="session-recovery">
          <SessionRecovery />
        </div>
      ),
      ended,
    }),
    [settled, ended],
  );
  return <App client={client} auth={auth} />;
}

export function SessionApp() {
  return (
    <AccountSessionProvider>
      <ConnectedApp />
    </AccountSessionProvider>
  );
}

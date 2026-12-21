import {
  createContext,
  useContext,
  useEffect,
  useState,
  useSyncExternalStore,
  type ReactNode,
} from 'react';
import { createIdentityApi } from './identityApi';
import { createAccountSession, type AccountSession } from './session';
import { browserRevocationLock, browserSessionLock } from './sessionLock';
import {
  pendingLogoutPrefix,
  sessionEpochKey,
  sessionLoginKey,
} from './sessionStorage';

const channelName = 'tronee.account-change.v1';
const AccountContext = createContext<AccountSession | null>(null);

export function AccountSessionProvider({
  enabled = true,
  children,
}: {
  enabled?: boolean;
  children: ReactNode;
}) {
  const [runtime] = useState(() => {
    let channel: BroadcastChannel | null = null;
    function notifyChange() {
      try {
        channel?.postMessage('changed');
      } catch {
        /* Session guards read storage even if delivery fails. */
      }
    }
    const session = createAccountSession(
      createIdentityApi(),
      browserSessionLock(),
      notifyChange,
      undefined,
      browserRevocationLock(),
    );
    return {
      session,
      connect() {
        session.attachLifecycle();
        try {
          channel = new BroadcastChannel(channelName);
        } catch {
          /* Use storage events when the channel is unavailable. */
        }
        const changed = () => {
          void session.otherTabChanged();
        };
        const onStorage = (event: StorageEvent) => {
          if (
            event.key === null ||
            event.key === sessionEpochKey ||
            event.key === sessionLoginKey ||
            event.key.startsWith(pendingLogoutPrefix)
          ) {
            changed();
          }
        };
        channel?.addEventListener('message', changed);
        window.addEventListener('storage', onStorage);
        return () => {
          channel?.removeEventListener('message', changed);
          channel?.close();
          channel = null;
          window.removeEventListener('storage', onStorage);
          session.dispose();
        };
      },
    };
  });

  useEffect(() => {
    if (!enabled) return;
    const disconnect = runtime.connect();
    void runtime.session.restore();
    function refreshPermissions() {
      const current = runtime.session.snapshot();
      if (current.kind === 'active') {
        void runtime.session
          .refreshWorkspaces(current.account.key)
          .catch(() => {});
      }
    }
    window.addEventListener('focus', refreshPermissions);
    return () => {
      disconnect();
      window.removeEventListener('focus', refreshPermissions);
    };
  }, [enabled, runtime]);

  return (
    <AccountContext.Provider value={runtime.session}>
      {children}
    </AccountContext.Provider>
  );
}

export function AccountSessionScope({
  session,
  children,
}: {
  session: AccountSession;
  children: ReactNode;
}) {
  return (
    <AccountContext.Provider value={session}>
      {children}
    </AccountContext.Provider>
  );
}

export function useAccountSession() {
  const session = useContext(AccountContext);
  if (!session) throw new Error('Missing account session.');
  const state = useSyncExternalStore(
    session.subscribe,
    session.snapshot,
    session.snapshot,
  );
  return { session, state };
}

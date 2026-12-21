import {
  createContext,
  useContext,
  useEffect,
  useState,
  useSyncExternalStore,
  type ReactNode,
} from 'react';
import { createIdentityApi } from './identityApi';
import {
  browserPendingLogoutStorage,
  createAccountSession,
  pendingLogoutStorageKey,
  type AccountSession,
} from './session';
import { browserSessionLock } from './sessionLock';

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
    function readChange() {
      try {
        return localStorage.getItem(channelName);
      } catch {
        return null;
      }
    }
    function notifyChange() {
      // This marker contains only a random revision. Reading it under the session
      // lock closes the gap before the other tab's event handler runs.
      try {
        localStorage.setItem(channelName, crypto.randomUUID());
      } catch {
        /* The channel still signals when storage is unavailable. */
      }
      channel?.postMessage('changed');
    }
    const session = createAccountSession(
      createIdentityApi(),
      browserSessionLock(),
      notifyChange,
      readChange,
      browserPendingLogoutStorage(),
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
        const changed = () => session.otherTabChanged();
        const onStorage = (event: StorageEvent) => {
          if (
            event.key === channelName ||
            event.key === pendingLogoutStorageKey ||
            event.key === null ||
            session.snapshot().kind === 'logout-error'
          ) {
            changed();
          }
        };
        channel?.addEventListener('message', changed);
        window.addEventListener('storage', onStorage);
        return () => {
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

export function useAccountSession() {
  const session = useContext(AccountContext);
  if (!session) throw new Error('Missing account session.');
  const state = useSyncExternalStore(session.subscribe, session.snapshot);
  return { session, state };
}

import {
  createContext,
  useContext,
  useEffect,
  useState,
  useSyncExternalStore,
  type ReactNode,
} from 'react';
import { createIdentityApi, type IdentityApi } from './identityApi';
import {
  browserSessionSidStore,
  createAccountSession,
  type AccountSession,
  type SessionSidStore,
} from './session';
import { browserSessionLock, type SessionLock } from './sessionLock';

const channelName = 'tronee.account-change.v1';
const hintStorageKey = 'tronee.session-hint.v1';
const AccountContext = createContext<AccountSession | null>(null);

export function AccountSessionProvider({
  enabled = true,
  api,
  lock,
  sidStore,
  children,
}: {
  enabled?: boolean;
  api?: IdentityApi;
  lock?: SessionLock;
  sidStore?: SessionSidStore;
  children: ReactNode;
}) {
  const [runtime] = useState(() => {
    let channel: BroadcastChannel | null = null;
    function notifyChange() {
      // Hints only; each tab verifies session state with the server.
      try {
        channel?.postMessage('changed');
      } catch {
        /* Ignore BroadcastChannel delivery failures. */
      }
      try {
        globalThis.localStorage?.setItem(
          hintStorageKey,
          `${Date.now()}-${Math.random()}`,
        );
      } catch {
        /* Ignore blocked storage; BroadcastChannel and periodic recheck cover hints. */
      }
    }
    const session = createAccountSession(
      api ?? createIdentityApi(),
      lock ?? browserSessionLock(),
      notifyChange,
      { sidStore: sidStore ?? browserSessionSidStore() },
    );
    return {
      session,
      connect() {
        session.attachLifecycle();
        try {
          channel = new BroadcastChannel(channelName);
        } catch {
          /* Fall back to storage events and focus/visibility/periodic checks. */
        }
        const changed = () => {
          void session.otherTabChanged();
        };
        const onStorage = (event: StorageEvent) => {
          if (event.key === null || event.key === hintStorageKey) {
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
    const kind = runtime.session.snapshot().kind;
    if (kind !== 'logout-error' && kind !== 'signing-out') {
      void runtime.session.restore();
    }
    return () => {
      disconnect();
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

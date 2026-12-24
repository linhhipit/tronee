import { useMemo, useState } from 'react';
import { useAccountSession } from './AccountSession';
import { createAccountRequest } from './accountRequest';

// The account of a page listed in accountRoutes. It stays while the same
// session is being checked, so the page keeps its input, and goes once that
// session has ended. The request function outlives token renewals.
export function useSessionAccount() {
  const { session, state } = useAccountSession();
  const active = state.kind === 'active' ? state.account : null;
  const [last, setLast] = useState(active);
  const checking =
    state.kind === 'loading' ||
    state.kind === 'checking' ||
    state.kind === 'error';
  const kept = checking && last && session.isOpen(last.session) ? last : null;
  const account = active ?? kept;
  if (last !== account) setLast(account);
  const sessionId = account?.session;
  const request = useMemo(
    () =>
      sessionId === undefined ? null : createAccountRequest(session, sessionId),
    [session, sessionId],
  );
  return { session, state, account, request };
}

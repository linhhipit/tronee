import { IdentityError } from './identityApi.ts';
import type { AccountSession } from './session.ts';

export type AccountRequest = (
  path: string,
  init?: RequestInit,
) => Promise<Response>;

// Sends requests for one session of one account. It keeps working after a token
// renewal or new rights, and refuses once that session has ended in this tab.
export function createAccountRequest(
  session: AccountSession,
  sessionId: number,
): AccountRequest {
  function currentKey() {
    const state = session.snapshot();
    return state.kind === 'active' && state.account.session === sessionId
      ? state.account.key
      : null;
  }

  return async function request(path, init) {
    const key = currentKey();
    if (key === null) throw new IdentityError(401, 'session_invalid');
    try {
      return await session.request(key, path, init);
    } catch (error) {
      // A read that a renewal overtook is safe to send once more. A write is not:
      // the caller decides after it has looked at the record again.
      const method = (init?.method ?? 'GET').toUpperCase();
      const next = currentKey();
      if (
        (method !== 'GET' && method !== 'HEAD') ||
        next === null ||
        next === key ||
        init?.signal?.aborted ||
        !(error instanceof IdentityError && error.code === 'session_invalid')
      ) {
        throw error;
      }
      return session.request(next, path, init);
    }
  };
}

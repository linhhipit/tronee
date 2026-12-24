import { IdentityError, type ApiRequestInit } from './identityApi.ts';
import type { AccountSession } from './session.ts';

export type AccountRequest = (
  path: string,
  init?: ApiRequestInit,
) => Promise<Response>;

// Sends requests for one session of one account. It keeps working after a token
// renewal or new rights, and refuses once that session has ended in this tab.
export function createAccountRequest(
  session: AccountSession,
  sessionId: number,
): AccountRequest {
  function currentKey() {
    const state = session.snapshot();
    return session.isOpen(sessionId) && state.kind === 'active'
      ? state.account.key
      : null;
  }

  // The page that asked is gone, but the session is not. Finish its check, which
  // reuses a refresh that is still on the way.
  function resumeCheck() {
    const state = session.snapshot();
    if (
      session.isOpen(sessionId) &&
      state.kind === 'error' &&
      state.error instanceof IdentityError &&
      state.error.code === 'session_check_interrupted'
    ) {
      void session.restore();
    }
  }

  async function send(key: number, path: string, init?: ApiRequestInit) {
    try {
      return await session.request(key, path, init);
    } catch (error) {
      if (init?.signal?.aborted) resumeCheck();
      throw error;
    }
  }

  return async function request(path, init) {
    const method = (init?.method ?? 'GET').toUpperCase();
    const key = currentKey();
    // A write is never held back or sent twice: the caller decides after it has
    // looked at the record again.
    if (method !== 'GET' && method !== 'HEAD') {
      if (key !== null) return send(key, path, init);
      throw session.isOpen(sessionId)
        ? new IdentityError(503, 'session_check_interrupted')
        : new IdentityError(401, 'session_invalid');
    }

    // A read waits while its session is being checked. One that a renewal, new
    // rights or a failed check overtook is sent once more.
    const first = key ?? (await session.whenActive(sessionId, init?.signal));
    try {
      return await send(first, path, init);
    } catch (error) {
      const overtaken =
        currentKey() === null ||
        (currentKey() !== first &&
          error instanceof IdentityError &&
          error.code === 'session_invalid');
      if (init?.signal?.aborted || !overtaken || !session.isOpen(sessionId))
        throw error;
      const next = await session.whenActive(sessionId, init?.signal);
      return send(next, path, init);
    }
  };
}

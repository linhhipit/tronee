import {
  IdentityError,
  type AccessCredential,
  type AccountAccess,
  type IdentityApi,
} from "../api/identityApi.ts";

export interface SessionPreference {
  mayRestore(): Promise<boolean>;
  setMayRestore(value: boolean): Promise<void>;
}

export type SessionState =
  | { readonly status: "starting" }
  | { readonly status: "guest"; readonly expired?: boolean }
  | { readonly status: "unavailable" }
  | {
      readonly status: "ready";
      readonly id: number;
      readonly account: AccountAccess;
      readonly expiresAt: number;
    };

export function createAccountSession(
  api: IdentityApi,
  preference: SessionPreference,
  now: () => number = Date.now,
) {
  let state: SessionState = { status: "starting" };
  let credential: AccessCredential | null = null;
  let activeAccount: string | null = null;
  let generation = 0;
  let queue = Promise.resolve();
  let refreshOperation: Promise<void> | null = null;
  let firstRestore: Promise<void> | null = null;
  let logoutOperation: Promise<void> | null = null;
  let loggingIn = false;
  let lockedOut = false;
  const listeners = new Set<() => void>();

  function publish(value: SessionState) {
    state = value;
    for (const listener of listeners) listener();
  }

  function serial<T>(operation: () => Promise<T>) {
    const result = queue.then(operation);
    queue = result.then(
      () => {},
      () => {},
    );
    return result;
  }

  function clear(expired = false) {
    generation++;
    credential = null;
    activeAccount = null;
    lockedOut = true;
    publish({ status: "guest", expired });
  }

  async function publishAccount(id: number, next: AccessCredential) {
    if (next.expiresAt <= now()) throw new IdentityError(401);
    const account = await api.account(next.token);
    if (id !== generation) return;
    // Cookie rotation must not attach a different principal to an existing view.
    if (activeAccount && activeAccount !== account.profile.id) {
      throw new IdentityError(401, "session_account_changed");
    }
    credential = next;
    activeAccount = account.profile.id;
    publish({ status: "ready", id, account, expiresAt: next.expiresAt });
  }

  async function recover(id: number, rejected?: AccessCredential) {
    if (id !== generation || lockedOut) return;
    try {
      let next = credential;
      const canRetryRead = !!next && !rejected && next.expiresAt > now();
      if (!next || next === rejected || next.expiresAt <= now()) {
        next = await api.refresh();
        if (id !== generation) return;
        // Keep the rotation in memory, even if a following profile read is offline.
        credential = next;
      }
      try {
        await publishAccount(id, next);
      } catch (error) {
        if (
          id !== generation ||
          !canRetryRead ||
          !(error instanceof IdentityError && error.status === 401) ||
          error.code === "session_account_changed" ||
          next !== credential
        ) {
          throw error;
        }
        // A still-valid-looking access token can have expired server-side.
        const renewed = await api.refresh();
        if (id !== generation) return;
        credential = renewed;
        await publishAccount(id, renewed);
      }
    } catch (error) {
      if (id !== generation) return;
      if (error instanceof IdentityError && error.status === 401) {
        clear(true);
        await preference.setMayRestore(false).catch(() => {});
      } else {
        publish({ status: "unavailable" });
      }
    }
  }

  function refresh(rejected?: AccessCredential) {
    if (lockedOut) return Promise.resolve();
    if (refreshOperation) return refreshOperation;
    const id = generation;
    const operation = serial(() => recover(id, rejected));
    refreshOperation = operation;
    void operation.then(() => {
      if (refreshOperation === operation) refreshOperation = null;
    });
    return operation;
  }

  return {
    getSnapshot: () => state,
    subscribe(listener: () => void) {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
    restore() {
      firstRestore ??= serial(async () => {
        const id = generation;
        const restore = await preference.mayRestore().catch(() => false);
        if (id !== generation || lockedOut) return;
        if (!restore) {
          clear();
          return;
        }
        await recover(id);
      });
      return firstRestore;
    },
    refresh: () => refresh(),
    async login(email: string, password: string) {
      if (state.status !== "guest" || logoutOperation || loggingIn) {
        throw new IdentityError(409);
      }
      clear();
      const id = generation;
      loggingIn = true;
      return serial(async () => {
        try {
          // A new or unconfirmed cookie must never restore an old account.
          await preference.setMayRestore(false);
          if (id !== generation) return;
          const next = await api.login(email, password);
          if (id !== generation) return;
          if (next.expiresAt <= now()) throw new IdentityError(401);
          const account = await api.account(next.token);
          if (id !== generation) return;
          await preference.setMayRestore(true);
          if (id !== generation) return;
          lockedOut = false;
          credential = next;
          activeAccount = account.profile.id;
          publish({ status: "ready", id, account, expiresAt: next.expiresAt });
        } catch (error) {
          if (id === generation) clear();
          throw error;
        } finally {
          loggingIn = false;
        }
      });
    },
    logout() {
      if (logoutOperation) return logoutOperation;
      clear();
      const operation = serial(async () => {
        // Persist the local sign-out before revoking the server cookie.
        const disabled = await preference.setMayRestore(false).then(
          () => true,
          () => false,
        );
        await api.logout();
        if (!disabled) await preference.setMayRestore(false);
      });
      logoutOperation = operation;
      function done() {
        if (logoutOperation === operation) logoutOperation = null;
      }
      void operation.then(done, done);
      return operation;
    },
    async authorized(
      id: number,
      path: string,
      options: Parameters<IdentityApi["authorized"]>[2] = {},
    ) {
      function check() {
        if (generation !== id || state.status !== "ready" || !credential) {
          throw new IdentityError(401);
        }
        if (options.signal?.aborted) throw new IdentityError(0);
        return credential;
      }

      let current = check();
      if (current.expiresAt <= now()) {
        await refresh(current);
        current = check();
      }
      try {
        const value = await api.authorized(path, current.token, options);
        check();
        return value;
      } catch (error) {
        check();
        if (!(error instanceof IdentityError && error.status === 401)) {
          throw error;
        }
      }
      await refresh(current);
      const renewed = check();
      // A concurrent foreground recheck may have reused the same credential.
      if (renewed === current) await refresh(current);
      try {
        const value = await api.authorized(path, check().token, options);
        check();
        return value;
      } catch (error) {
        if (
          generation === id &&
          error instanceof IdentityError &&
          error.status === 401
        ) {
          clear(true);
          await preference.setMayRestore(false).catch(() => {});
        }
        throw error;
      }
    },
  };
}

export type AccountSession = ReturnType<typeof createAccountSession>;

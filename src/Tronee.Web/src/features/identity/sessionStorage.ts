export type LogoutIntent = Readonly<{ epoch: string; logoutId: string }>;
type StoredSession = {
  epoch: string | null;
  pending: LogoutIntent | null;
  blocked: boolean;
};
type WriteResult = 'ok' | 'stale' | 'unavailable';
type StorageAccess = Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>;

export const sessionEpochKey = 'tronee.session-epoch.v1';
export const sessionLoginKey = 'tronee.session-login.v1';
export const pendingLogoutPrefix = 'tronee.logout-pending.v2.';
export const pendingLogoutKey = (epoch: string) => pendingLogoutPrefix + epoch;
const marker = ({ epoch, logoutId }: LogoutIntent) => epoch + ':' + logoutId;
type LoginAttempt = {
  fence: string;
  previousFence: string | null;
  previousEpoch: string | null;
};

// Each epoch names one server session and therefore one logical revocation.
// Concurrent tabs derive the same opaque ID even if both see an empty marker.
export const logoutIntent = (epoch: string): LogoutIntent => ({
  epoch,
  logoutId: epoch.slice(-32),
});

export function sessionStorage(
  getStorage: () => StorageAccess | undefined = () => globalThis.localStorage,
) {
  function read(): StoredSession | null {
    try {
      const storage = getStorage();
      if (!storage) return null;
      if (storage.getItem(sessionLoginKey)) {
        return { epoch: null, blocked: true, pending: null };
      }
      const epoch = storage.getItem(sessionEpochKey);
      const intent = epoch ? logoutIntent(epoch) : null;
      const pending =
        intent &&
        storage.getItem(pendingLogoutKey(intent.epoch)) === marker(intent)
          ? intent
          : null;
      // A login may have completed between the two reads in another tab.
      if (
        epoch !== storage.getItem(sessionEpochKey) ||
        storage.getItem(sessionLoginKey)
      )
        return null;
      return { epoch, blocked: false, pending };
    } catch {
      return null;
    }
  }

  function probe() {
    try {
      const storage = getStorage();
      if (!storage) return false;
      const key = 'tronee.session-probe.v1.' + crypto.randomUUID();
      const value = crypto.randomUUID();
      let written: boolean;
      try {
        storage.setItem(key, value);
        written = storage.getItem(key) === value;
      } finally {
        storage.removeItem(key);
      }
      return written && storage.getItem(key) === null;
    } catch {
      return false;
    }
  }

  function beginLogin(): LoginAttempt | null {
    try {
      const storage = getStorage();
      if (!storage || !probe()) return null;
      const previousEpoch = storage.getItem(sessionEpochKey);
      const previousFence = storage.getItem(sessionLoginKey);
      const fence = crypto.randomUUID();
      storage.setItem(sessionLoginKey, fence);
      return storage.getItem(sessionLoginKey) === fence
        ? { fence, previousEpoch, previousFence }
        : null;
    } catch {
      return null;
    }
  }

  function cancelLogin({ fence, previousFence }: LoginAttempt) {
    try {
      const storage = getStorage();
      if (storage?.getItem(sessionLoginKey) !== fence) return;
      if (previousFence === null) storage.removeItem(sessionLoginKey);
      else storage.setItem(sessionLoginKey, previousFence);
    } catch {
      // A surviving fence keeps restore and logout closed until another login.
    }
  }

  function commit({ fence, previousEpoch }: LoginAttempt, epoch: string) {
    try {
      const storage = getStorage();
      if (storage?.getItem(sessionLoginKey) !== fence) return false;
      // Leave the fence in place until epoch and marker readbacks succeed.
      if (previousEpoch) {
        storage.removeItem(pendingLogoutKey(previousEpoch));
        if (storage.getItem(pendingLogoutKey(previousEpoch)) !== null)
          return false;
      }
      storage.setItem(sessionEpochKey, epoch);
      if (storage.getItem(sessionEpochKey) !== epoch) return false;
      storage.removeItem(sessionLoginKey);
      return true;
    } catch {
      return false;
    }
  }

  function mark(intent: LogoutIntent): WriteResult {
    try {
      const storage = getStorage();
      if (!storage) return 'unavailable';
      const key = pendingLogoutKey(intent.epoch);
      const value = marker(intent);
      if (storage.getItem(sessionLoginKey)) return 'unavailable';
      if (storage.getItem(sessionEpochKey) !== intent.epoch) return 'stale';
      // Scope the key to the epoch as well as its value. A timer in a different
      // tab cannot overwrite a replacement epoch's marker between operations.
      storage.setItem(key, value);
      if (storage.getItem(sessionLoginKey)) return 'unavailable';
      if (storage.getItem(sessionEpochKey) !== intent.epoch) return 'stale';
      return storage.getItem(key) === value ? 'ok' : 'unavailable';
    } catch {
      return 'unavailable';
    }
  }

  function clear(intent: LogoutIntent): WriteResult {
    try {
      const storage = getStorage();
      if (!storage) return 'unavailable';
      if (storage.getItem(sessionLoginKey)) return 'unavailable';
      if (storage.getItem(sessionEpochKey) !== intent.epoch) return 'stale';
      const key = pendingLogoutKey(intent.epoch);
      if (storage.getItem(key) === marker(intent)) {
        storage.removeItem(key);
        if (storage.getItem(key) === marker(intent)) return 'unavailable';
      }
      return 'ok';
    } catch {
      return 'unavailable';
    }
  }

  return { read, probe, beginLogin, cancelLogin, commit, mark, clear };
}

export type SessionStorage = ReturnType<typeof sessionStorage>;

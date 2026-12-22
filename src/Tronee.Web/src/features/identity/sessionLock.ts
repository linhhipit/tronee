import { IdentityError } from './identityApi.ts';

export type SessionLock = <T>(operation: () => Promise<T>) => Promise<T>;
const name = 'tronee-session';
const unavailable = () => new IdentityError(503, 'session_lock_unavailable');

function openDatabase(factory: IDBFactory) {
  return new Promise<IDBDatabase>((resolve, reject) => {
    const request = factory.open(name, 1);
    let blocked = false;
    request.onupgradeneeded = () => request.result.createObjectStore('lock');
    request.onblocked = () => {
      blocked = true;
      reject(unavailable());
    };
    request.onerror = () => reject(unavailable());
    request.onsuccess = () => {
      if (blocked) request.result.close();
      else resolve(request.result);
    };
  });
}

async function indexedDbLock<T>(
  factory: IDBFactory,
  operation: () => Promise<T>,
) {
  const database = await openDatabase(factory);
  try {
    return await new Promise<T>((resolve, reject) => {
      // A readwrite transaction is exclusive across connections to this store.
      // Keep a request queued until the HTTP write settles so a second tab waits.
      const transaction = database.transaction('lock', 'readwrite');
      const store = transaction.objectStore('lock');
      let result: Promise<T> | undefined;
      let finished = false;
      function hold() {
        store.get(name).onsuccess = () => {
          if (!result) {
            result = Promise.resolve().then(operation);
            void result.then(
              () => {
                finished = true;
              },
              () => {
                finished = true;
              },
            );
          }
          if (!finished) hold();
        };
      }
      transaction.onabort = () => reject(unavailable());
      transaction.oncomplete = () => {
        if (result) void result.then(resolve, reject);
        else reject(unavailable());
      };
      hold();
    });
  } finally {
    database.close();
  }
}

export function browserSessionLock(
  locks: LockManager | null | undefined = globalThis.navigator?.locks,
  database: IDBFactory | null | undefined = globalThis.indexedDB,
): SessionLock {
  return async function lock<T>(operation: () => Promise<T>) {
    if (locks) {
      let entered = false;
      try {
        return await locks.request(name, { mode: 'exclusive' }, () => {
          entered = true;
          return operation();
        });
      } catch (error) {
        if (entered) throw error;
        throw unavailable();
      }
    }
    if (database) return indexedDbLock(database, operation);
    throw unavailable();
  };
}

/** A revocation lock is held for the lifetime of an unconfirmed logout. */
export function browserRevocationLock(
  locks: LockManager | null | undefined = globalThis.navigator?.locks,
) {
  const releases = new Map<string, () => void>();
  return {
    available: Boolean(locks),
    async held(epoch: string): Promise<boolean> {
      if (!locks) return true;
      const name = 'tronee.revocation.' + epoch;
      try {
        const state = await locks.query();
        return (state.held ?? []).some(
          (lock) => lock.name === name && lock.mode === 'exclusive',
        );
      } catch {
        return true;
      }
    },
    async acquire(epoch: string): Promise<boolean> {
      if (!locks) return false;
      const name = 'tronee.revocation.' + epoch;
      if (releases.has(epoch)) return true;
      let release: (() => void) | undefined;
      let ready!: (acquired: boolean) => void;
      const acquired = new Promise<boolean>((resolve) => (ready = resolve));
      const hold = new Promise<void>((resolve) => (release = resolve));
      void locks
        .request(
          name,
          { mode: 'exclusive', ifAvailable: true },
          async (lock) => {
            if (!lock) {
              ready(false);
              return;
            }
            if (!release) {
              ready(false);
              return;
            }
            releases.set(epoch, release);
            ready(true);
            await hold;
            releases.delete(epoch);
          },
        )
        .catch(() => ready(false));
      return acquired;
    },
    release(epoch: string) {
      releases.get(epoch)?.();
    },
    async waitForRelease(epoch: string, signal: AbortSignal): Promise<boolean> {
      if (!locks || signal.aborted) return false;
      const name = 'tronee.revocation.' + epoch;
      try {
        return await locks.request(name, { mode: 'shared', signal }, (lock) =>
          Boolean(lock),
        );
      } catch {
        return false;
      }
    },
  };
}

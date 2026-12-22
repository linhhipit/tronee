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

type LockEntry = {
  readonly name: string;
  readonly mode: LockMode;
};

type QueuedRequest = {
  readonly name: string;
  readonly mode: LockMode;
  readonly signal: AbortSignal | undefined;
  readonly callback: LockGrantedCallback<unknown>;
  readonly resolve: (value: unknown) => void;
  readonly reject: (reason: unknown) => void;
  aborted: boolean;
  onAbort?: () => void;
};

/**
 * Realistic in-memory Web Locks (LockManager) test double:
 * - exclusive and shared modes with FIFO queue semantics
 * - ifAvailable returns null asynchronously when contended or acquire-faulted
 * - AbortSignal cancels queued waiters cleanly
 * - release happens asynchronously only after the lock callback promise settles
 * - optional release barrier to test notifications arriving before lock release
 */
export function createFakeLockManager() {
  const held = new Map<string, Set<LockEntry>>();
  const queue: QueuedRequest[] = [];
  let failAcquire = false;
  let releaseBarrier: Promise<void> | undefined;
  let openBarrier: (() => void) | undefined;

  function activeSet(name: string) {
    let set = held.get(name);
    if (!set) {
      set = new Set();
      held.set(name, set);
    }
    return set;
  }

  function hasQueuedEarlier(name: string, before?: QueuedRequest) {
    for (const item of queue) {
      if (item === before) break;
      if (!item.aborted && item.name === name) return true;
    }
    return false;
  }

  function canGrant(name: string, mode: LockMode, waiter?: QueuedRequest) {
    const active = held.get(name);
    if (mode === 'exclusive') {
      return (!active || active.size === 0) && !hasQueuedEarlier(name, waiter);
    }
    // Shared mode can run concurrently with other shared holders unless an
    // exclusive holder is active or an earlier exclusive waiter is queued.
    if (active) {
      for (const entry of active) {
        if (entry.mode === 'exclusive') return false;
      }
    }
    for (const item of queue) {
      if (item === waiter) break;
      if (!item.aborted && item.name === name && item.mode === 'exclusive') {
        return false;
      }
    }
    return true;
  }

  function grant(
    name: string,
    mode: LockMode,
    callback: LockGrantedCallback<unknown>,
    resolve: (value: unknown) => void,
    reject: (reason: unknown) => void,
  ) {
    const entry: LockEntry = { name, mode };
    const set = activeSet(name);
    set.add(entry);
    const lock: Lock = { name, mode };
    void Promise.resolve()
      .then(() => callback(lock))
      .then(
        async (value) => {
          if (mode === 'exclusive' && releaseBarrier) {
            await releaseBarrier;
          }
          // Release asynchronously after callback settles, matching Web Locks.
          await Promise.resolve();
          set.delete(entry);
          if (set.size === 0) held.delete(name);
          pump();
          resolve(value);
        },
        async (error) => {
          if (mode === 'exclusive' && releaseBarrier) {
            await releaseBarrier;
          }
          await Promise.resolve();
          set.delete(entry);
          if (set.size === 0) held.delete(name);
          pump();
          reject(error);
        },
      );
  }

  function pump() {
    let progressed = true;
    while (progressed) {
      progressed = false;
      for (let i = 0; i < queue.length; i++) {
        const item = queue[i];
        if (!item || item.aborted) continue;
        if (canGrant(item.name, item.mode, item)) {
          queue.splice(i, 1);
          if (item.signal && item.onAbort) {
            item.signal.removeEventListener('abort', item.onAbort);
          }
          grant(item.name, item.mode, item.callback, item.resolve, item.reject);
          progressed = true;
          break;
        }
      }
    }
  }

  function request<T>(
    name: string,
    callback: LockGrantedCallback<T>,
  ): Promise<T>;
  function request<T>(
    name: string,
    options: LockOptions,
    callback: LockGrantedCallback<T>,
  ): Promise<T>;
  function request<T>(
    name: string,
    optionsOrCallback: LockOptions | LockGrantedCallback<T>,
    maybeCallback?: LockGrantedCallback<T>,
  ): Promise<T> {
    const options: LockOptions =
      typeof optionsOrCallback === 'function' ? {} : optionsOrCallback;
    const callback = (
      typeof optionsOrCallback === 'function'
        ? optionsOrCallback
        : maybeCallback!
    ) as LockGrantedCallback<unknown>;
    const mode: LockMode = options.mode ?? 'exclusive';
    const signal = options.signal;

    if (signal?.aborted) {
      return Promise.reject(new DOMException('Lock aborted', 'AbortError'));
    }

    if (options.ifAvailable) {
      if (failAcquire || !canGrant(name, mode)) {
        return Promise.resolve().then(() => callback(null)) as Promise<T>;
      }
      return new Promise<T>((resolve, reject) => {
        grant(
          name,
          mode,
          callback,
          resolve as (value: unknown) => void,
          reject,
        );
      });
    }

    return new Promise<T>((resolve, reject) => {
      const item: QueuedRequest = {
        name,
        mode,
        signal,
        callback,
        resolve: resolve as (value: unknown) => void,
        reject,
        aborted: false,
      };
      if (signal) {
        item.onAbort = () => {
          item.aborted = true;
          const index = queue.indexOf(item);
          if (index >= 0) queue.splice(index, 1);
          reject(new DOMException('Lock aborted', 'AbortError'));
          pump();
        };
        signal.addEventListener('abort', item.onAbort, { once: true });
      }
      queue.push(item);
      pump();
    });
  }

  const locks: LockManager = {
    request,

    async query(): Promise<LockManagerSnapshot> {
      const heldInfo: LockInfo[] = [];
      for (const set of held.values()) {
        for (const entry of set) {
          heldInfo.push({ name: entry.name, mode: entry.mode });
        }
      }
      const pendingInfo: LockInfo[] = queue
        .filter((item) => !item.aborted)
        .map((item) => ({ name: item.name, mode: item.mode }));
      return { held: heldInfo, pending: pendingInfo };
    },
  };

  return {
    locks,
    setFailAcquire(value: boolean) {
      failAcquire = value;
    },
    pauseExclusiveRelease() {
      if (!releaseBarrier) {
        releaseBarrier = new Promise<void>((resolve) => {
          openBarrier = resolve;
        });
      }
    },
    resumeExclusiveRelease() {
      const release = openBarrier;
      openBarrier = undefined;
      releaseBarrier = undefined;
      release?.();
    },
    isHeld(name: string) {
      const set = held.get(name);
      return Boolean(set && set.size > 0);
    },
    isExclusiveHeld(name: string) {
      const set = held.get(name);
      if (!set) return false;
      for (const entry of set) {
        if (entry.mode === 'exclusive') return true;
      }
      return false;
    },
    pendingCount(name?: string) {
      return queue.filter(
        (item) => !item.aborted && (!name || item.name === name),
      ).length;
    },
    reset() {
      failAcquire = false;
      this.resumeExclusiveRelease();
      held.clear();
      while (queue.length) {
        const item = queue.pop();
        if (item) {
          item.aborted = true;
          if (item.signal && item.onAbort) {
            item.signal.removeEventListener('abort', item.onAbort);
          }
          item.reject(new DOMException('Reset', 'AbortError'));
        }
      }
    },
  };
}

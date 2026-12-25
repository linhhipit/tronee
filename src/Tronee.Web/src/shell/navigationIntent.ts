import { contractIdFrom } from './noticeNavigation.ts';

const storageKey = 'tronee.navigation-intent.v1';
const maxAge = 30 * 60 * 1000;
const contractPrefix = '/hop-dong/';

// Pages of an account that open again after sign-in, one pattern for each route.
const uuid = '[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}';
const accountPages = [
  '/kyc',
  '/yeu-cau-thue',
  `/yeu-cau-thue/${uuid}`,
  `/yeu-cau-thue/gui/${uuid}`,
  `/yeu-cau-thue/gui/${uuid}/phong/${uuid}`,
  '/chu-tro/yeu-cau-thue',
  `/chu-tro/yeu-cau-thue/${uuid}`,
  '/quan-tri/duyet-tai-san',
  `/quan-tri/duyet-tai-san/${uuid}`,
  '/tai-san',
  '/tai-san/nop-ho-so',
  `/tai-san/${uuid}`,
  `/tai-san/${uuid}/nop-lai`,
  `/tai-san/${uuid}/phong/tao`,
  `/tai-san/${uuid}/phong/${uuid}`,
  '/tin-nhan',
  `/tin-nhan/${uuid}`,
  `/tin-nhan/moi/${uuid}`,
  `/tin-nhan/moi/${uuid}/phong/${uuid}`,
].map((pattern) => new RegExp(`^${pattern}$`, 'i'));

type Intent = {
  readonly path: string;
  readonly createdAt: number;
  readonly accountId?: string;
};

type IntentState =
  | { readonly status: 'idle' | 'expired' }
  | { readonly status: 'pending'; readonly intent: Intent };

export function accountPagePath(value: unknown): string | null {
  // A pattern alone would let a trailing line break through.
  return typeof value === 'string' &&
    !/\s/.test(value) &&
    accountPages.some((page) => page.test(value))
    ? value
    : null;
}

export function safeNavigationPath(value: unknown): string | null {
  if (value === '/thong-bao') return value;
  const page = accountPagePath(value);
  if (page) return page;
  if (typeof value !== 'string' || !value.startsWith(contractPrefix))
    return null;
  const id = contractIdFrom(value.slice(contractPrefix.length));
  return id ? contractPrefix + id : null;
}

export function createNavigationIntentStore(
  storage: Pick<Storage, 'getItem' | 'setItem' | 'removeItem'> | null,
  now = Date.now,
) {
  let memory: string | null = null;
  let useMemory = storage === null;

  function persist(value: string | null) {
    memory = value;
    if (!storage || useMemory) return;
    try {
      if (value === null) storage.removeItem(storageKey);
      else storage.setItem(storageKey, value);
    } catch {
      useMemory = true;
    }
  }

  function read(expectedPath?: string): IntentState {
    let raw = memory;
    try {
      if (storage && !useMemory) raw = storage.getItem(storageKey);
      if (!raw) return { status: 'idle' };
      const value = JSON.parse(raw) as Partial<Intent> | null;
      const path = safeNavigationPath(value?.path);
      const createdAt = value?.createdAt;
      const accountId = value?.accountId;
      const time = now();
      if (
        path &&
        typeof createdAt === 'number' &&
        Number.isFinite(createdAt) &&
        createdAt >= 0 &&
        createdAt <= time &&
        (accountId === undefined ||
          (typeof accountId === 'string' &&
            accountId.length > 0 &&
            accountId.length <= 128))
      ) {
        if (time - createdAt < maxAge) {
          return {
            status: 'pending',
            intent: {
              path,
              createdAt,
              ...(accountId === undefined ? {} : { accountId }),
            },
          };
        }
        persist(null);
        return {
          status: expectedPath && path !== expectedPath ? 'idle' : 'expired',
        };
      }
    } catch {
      // Invalid or inaccessible storage cannot supply a navigation target.
    }
    persist(null);
    return { status: 'idle' };
  }

  return {
    read,
    remember(value: unknown, accountId?: string): boolean {
      const path = safeNavigationPath(value);
      if (!path) return false;
      const previous = read();
      if (previous.status === 'pending' && previous.intent.path === path)
        return true;
      persist(JSON.stringify({ path, createdAt: now(), accountId }));
      return true;
    },
    clear() {
      persist(null);
    },
  };
}

export function resumeNavigationIntent(
  intent: IntentState,
  accountId: string | null,
) {
  if (intent.status !== 'pending') return { status: intent.status } as const;
  if (!accountId) return { status: 'sign-in' } as const;
  if (intent.intent.accountId && intent.intent.accountId !== accountId) {
    return { status: 'switch-account' } as const;
  }
  return { status: 'checking', path: intent.intent.path } as const;
}

export type NavigationIntentStore = ReturnType<
  typeof createNavigationIntentStore
>;

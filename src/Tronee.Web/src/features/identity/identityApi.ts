type Credentials = { email: string; password: string };
type Registration = Credentials & { displayName: string };

export type Profile = {
  id: string;
  email: string;
  displayName: string;
  role: string;
  verifiedAt: string;
};

export type WorkspaceAccess = {
  allowedWorkspaces: string[];
  adminPermissions: string[];
  requiresAdminMfa: boolean;
};

type Access = { accessToken: string; expiresAt: string };

export class IdentityError extends Error {
  readonly status: number;
  readonly code: string;
  readonly retryAfter: number;
  constructor(status: number, code: string, retryAfter = 0) {
    super(code);
    this.status = status;
    this.code = code;
    this.retryAfter = retryAfter;
  }
}

export async function responseError(response: Response) {
  const body: unknown = await response.json().catch(() => null);
  const code =
    body &&
    typeof body === 'object' &&
    'code' in body &&
    typeof body.code === 'string'
      ? body.code
      : 'request_failed';
  const retryAfter = Number(response.headers.get('Retry-After'));
  return new IdentityError(
    response.status,
    code,
    Number.isSafeInteger(retryAfter) && retryAfter > 0 ? retryAfter : 0,
  );
}

export async function accountResponse<T>(response: Response): Promise<T> {
  if (!response.ok) throw await responseError(response);
  if (
    !response.headers
      .get('Content-Type')
      ?.toLowerCase()
      .includes('application/json')
  ) {
    throw new IdentityError(502, 'response_invalid');
  }
  return response.json() as Promise<T>;
}

export function createIdentityApi(fetcher: typeof fetch = fetch) {
  async function write(
    path: string,
    status?: number,
    body?: unknown,
    options: {
      bearer?: string | undefined;
      onUnauthorized?: (() => void) | undefined;
    } = {},
  ) {
    const headers = new Headers({ 'X-Tronee-Session': '1' });
    if (options.bearer) {
      headers.set('Authorization', 'Bearer ' + options.bearer);
    }
    if (body !== undefined) headers.set('Content-Type', 'application/json');
    const response = await fetcher('/api/auth/' + path, {
      method: 'POST',
      headers,
      ...(body === undefined ? {} : { body: JSON.stringify(body) }),
      credentials: 'same-origin',
      cache: 'no-store',
      redirect: 'error',
      signal: AbortSignal.timeout(15_000),
    });
    if (response.status === 401) options.onUnauthorized?.();
    if (!response.ok) throw await responseError(response);
    if (status !== undefined && response.status !== status)
      throw new IdentityError(502, 'response_invalid');
    return response;
  }

  function protectedRequest(path: string, bearer: string, init?: RequestInit) {
    // Feature adapters supply same-origin API paths. Reject redirects as well.
    if (
      !path.startsWith('/api/') ||
      path.includes('\\') ||
      new URL(path, 'https://tronee.invalid').pathname.slice(0, 5) !== '/api/'
    ) {
      throw new IdentityError(400, 'request_invalid');
    }
    const headers = new Headers(init?.headers);
    headers.set('Authorization', 'Bearer ' + bearer);
    const timeout = AbortSignal.timeout(15_000);
    return fetcher(path, {
      ...init,
      headers,
      credentials: 'same-origin',
      cache: 'no-store',
      redirect: 'error',
      signal: init?.signal ? AbortSignal.any([init.signal, timeout]) : timeout,
    });
  }

  async function readAccess(response: Response) {
    const value = await accountResponse<Access>(response);
    if (
      !value ||
      typeof value.accessToken !== 'string' ||
      !value.accessToken ||
      typeof value.expiresAt !== 'string' ||
      !Number.isFinite(Date.parse(value.expiresAt))
    ) {
      throw new IdentityError(502, 'response_invalid');
    }
    return value;
  }

  return {
    register: (input: Registration) => write('register', 202, input),
    resend: (email: string) => write('resend-verification', 202, { email }),
    verify: (token: string) => write('verify-email', 204, { token }),
    login: async (input: Credentials) =>
      readAccess(await write('login', 200, input)),
    refresh: async (onUnauthorized?: () => void) =>
      readAccess(await write('refresh', 200, undefined, { onUnauthorized })),
    logout: (sessionId?: string, bearer?: string) =>
      write('logout', 204, sessionId ? { sessionId } : undefined, { bearer }),
    protectedRequest,
  };
}

export type IdentityApi = ReturnType<typeof createIdentityApi>;

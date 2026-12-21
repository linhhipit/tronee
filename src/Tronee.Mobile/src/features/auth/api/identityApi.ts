export type AccountProfile = {
  readonly id: string;
  readonly email: string;
  readonly displayName: string;
};

export type CustomerWorkspace = "tenant" | "landlord";

export type AccountAccess = {
  readonly profile: AccountProfile;
  readonly workspaces: readonly CustomerWorkspace[];
};

export type AccessCredential = { token: string; expiresAt: number };

export class IdentityError extends Error {
  readonly status: number;
  readonly code?: string;

  constructor(status: number, code?: string) {
    super("Yêu cầu tài khoản không thành công.");
    this.status = status;
    this.code = code;
  }
}

export type IdentityTransport = (
  url: string,
  init: RequestInit,
) => Promise<Response>;

type Request = {
  method?: "GET" | "POST";
  body?: unknown;
  cookie?: boolean;
  bearer?: string;
  signal?: AbortSignal;
};

function payload(value: unknown): Record<string, unknown> {
  if (!value || typeof value !== "object" || Array.isArray(value)) {
    throw new IdentityError(0);
  }
  return value as Record<string, unknown>;
}

function credential(value: unknown): AccessCredential {
  const data = payload(value);
  const token = data.accessToken;
  const expiresAt =
    typeof data.expiresAt === "string" ? Date.parse(data.expiresAt) : NaN;
  if (
    typeof token !== "string" ||
    !/^[A-Za-z0-9._-]+$/.test(token) ||
    !Number.isFinite(expiresAt)
  ) {
    throw new IdentityError(0);
  }
  return { token, expiresAt };
}

function account(profile: unknown, access: unknown): AccountAccess {
  const { id, email, displayName } = payload(profile);
  const { allowedWorkspaces } = payload(access);
  if (
    typeof id !== "string" ||
    !/^[\da-f]{8}(?:-[\da-f]{4}){3}-[\da-f]{12}$/i.test(id) ||
    typeof email !== "string" ||
    typeof displayName !== "string" ||
    !Array.isArray(allowedWorkspaces)
  ) {
    throw new IdentityError(0);
  }

  const workspaces = (["tenant", "landlord"] as const).filter((name) =>
    allowedWorkspaces.includes(name),
  );
  return { profile: { id, email, displayName }, workspaces };
}

export function createIdentityApi(
  origin: string,
  transport: IdentityTransport,
) {
  // Keep every credential-bearing request on this exact configured HTTPS origin.
  const url = new URL(origin);
  if (url.protocol !== "https:" || url.origin !== origin) {
    throw new IdentityError(0);
  }

  async function request(path: string, options: Request = {}) {
    if (!/^\/api\/[a-z\d_/-]+(?:\?[^#\\\s]*)?$/i.test(path)) {
      throw new IdentityError(0);
    }

    const { method = "GET", body, cookie, bearer, signal } = options;
    const headers = new Headers({ Accept: "application/json" });
    if (method === "POST" && path.startsWith("/api/auth/")) {
      headers.set("X-Tronee-Session", "1");
    }
    if (body !== undefined) headers.set("Content-Type", "application/json");
    if (bearer) headers.set("Authorization", "Bearer " + bearer);

    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 12_000);
    const abort = () => controller.abort();
    signal?.addEventListener("abort", abort, { once: true });
    if (signal?.aborted) abort();
    try {
      const response = await transport(origin + path, {
        method,
        headers,
        body: body === undefined ? undefined : JSON.stringify(body),
        credentials: cookie ? "include" : "omit",
        redirect: "error",
        signal: controller.signal,
      });
      if (!response.ok) {
        const problem = await response.json().catch(() => null);
        const code = problem?.code;
        throw new IdentityError(
          response.status,
          typeof code === "string" ? code : undefined,
        );
      }
      return response.status === 204 || response.status === 202
        ? undefined
        : await response.json();
    } catch (error) {
      if (error instanceof IdentityError) throw error;
      throw new IdentityError(0);
    } finally {
      clearTimeout(timeout);
      signal?.removeEventListener("abort", abort);
    }
  }

  return {
    register(displayName: string, email: string, password: string) {
      return request("/api/auth/register", {
        method: "POST",
        body: { displayName, email, password },
      });
    },
    resendVerification(email: string) {
      return request("/api/auth/resend-verification", {
        method: "POST",
        body: { email },
      });
    },
    async login(email: string, password: string) {
      return credential(
        await request("/api/auth/login", {
          method: "POST",
          body: { email, password },
          cookie: true,
        }),
      );
    },
    async refresh() {
      return credential(
        await request("/api/auth/refresh", { method: "POST", cookie: true }),
      );
    },
    async logout() {
      await request("/api/auth/logout", { method: "POST", cookie: true });
    },
    async account(bearer: string) {
      const [profile, access] = await Promise.all([
        request("/api/auth/me", { bearer }),
        request("/api/auth/workspaces", { bearer }),
      ]);
      return account(profile, access);
    },
    authorized(
      path: string,
      bearer: string,
      options: Omit<Request, "bearer" | "cookie">,
    ) {
      return request(path, { ...options, bearer });
    },
  };
}

export type IdentityApi = ReturnType<typeof createIdentityApi>;

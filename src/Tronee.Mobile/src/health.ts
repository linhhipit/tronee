const healthPaths = {
  live: "/health/live",
  ready: "/health/ready",
} as const;

type HealthEndpoint = keyof typeof healthPaths;

export type HealthStatus =
  | "healthy"
  | "unavailable"
  | "unexpected"
  | "offline"
  | "timeout"
  | "cancelled";

export type HealthResults = Record<HealthEndpoint, HealthStatus>;

type HealthFetch = (
  url: string,
  options: {
    method: "GET";
    credentials: "omit";
    redirect: "error";
    signal: AbortSignal;
  },
) => Promise<{ status: number; redirected: boolean }>;

export async function checkHealth(
  origin: string,
  fetchHealth: HealthFetch,
  signal: AbortSignal,
): Promise<HealthResults> {
  async function check(endpoint: HealthEndpoint): Promise<HealthStatus> {
    if (signal.aborted) {
      return "cancelled";
    }

    const request = new AbortController();
    const cancel = () => request.abort();
    signal.addEventListener("abort", cancel);
    const timer = setTimeout(cancel, 5_000);

    try {
      const response = await fetchHealth(origin + healthPaths[endpoint], {
        method: "GET",
        credentials: "omit",
        redirect: "error",
        signal: request.signal,
      });

      if (request.signal.aborted) {
        return signal.aborted ? "cancelled" : "timeout";
      }
      if (response.redirected) {
        return "unexpected";
      }
      if (response.status === 200) {
        return "healthy";
      }
      return response.status === 503 ? "unavailable" : "unexpected";
    } catch {
      if (request.signal.aborted) {
        return signal.aborted ? "cancelled" : "timeout";
      }
      return "offline";
    } finally {
      clearTimeout(timer);
      signal.removeEventListener("abort", cancel);
    }
  }

  const [live, ready] = await Promise.all([check("live"), check("ready")]);
  return { live, ready };
}

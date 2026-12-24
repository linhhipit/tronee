export type HealthResult = 'available' | 'unavailable' | 'timeout';

export async function checkLiveness(): Promise<HealthResult> {
  const signal = AbortSignal.timeout(5_000);

  try {
    const response = await fetch('/health/live', {
      method: 'GET',
      cache: 'no-store',
      // Cloudflare Access on Development knows a visitor by a cookie.
      credentials: 'same-origin',
      mode: 'same-origin',
      redirect: 'error',
      signal,
    });

    // A static host may return the SPA's HTML for a missing API route.
    const mediaType = response.headers
      .get('content-type')
      ?.split(';')[0]
      ?.trim()
      .toLowerCase();
    if (response.status !== 200 || mediaType !== 'application/json') {
      return 'unavailable';
    }

    const body: unknown = await response.json();
    return typeof body === 'object' &&
      body !== null &&
      'status' in body &&
      body.status === 'healthy'
      ? 'available'
      : 'unavailable';
  } catch {
    return signal.aborted ? 'timeout' : 'unavailable';
  }
}

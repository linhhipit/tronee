import { useEffect, useState } from 'react';

// Loads again when `load` changes or on `reload`. The last answer stays on the
// page during a reload, so a form or a decision keeps its place.
export function useRentalData<T>(load: (signal: AbortSignal) => Promise<T>) {
  const [tick, setTick] = useState(0);
  const [loaded, setLoaded] = useState<{
    readonly load: typeof load;
    readonly data?: T;
    readonly error?: unknown;
  } | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    load(signal).then(
      (data) => {
        if (!signal.aborted) setLoaded({ load, data });
      },
      (error: unknown) => {
        if (!signal.aborted) setLoaded({ load, error });
      },
    );
    return () => controller.abort();
  }, [load, tick]);

  const current = loaded?.load === load ? loaded : null;
  return {
    data: current?.data,
    error: current?.error,
    reload: () => setTick((value) => value + 1),
    replace: (data: T) => setLoaded({ load, data }),
  };
}

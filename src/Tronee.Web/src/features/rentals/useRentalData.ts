import { useEffect, useRef, useState } from 'react';
import { isTemporary } from '../identity/identityApi.ts';

// Loads again when `load` changes or on `reload`. The last answer stays on the
// page during a reload and after a temporary failure, next to the error, so a form
// or a decision keeps its place and its text. A refusal takes the answer away.
export function useRentalData<T>(load: (signal: AbortSignal) => Promise<T>) {
  const [tick, setTick] = useState(0);
  const reading = useRef<AbortController | null>(null);
  const [loaded, setLoaded] = useState<{
    readonly load: typeof load;
    readonly data?: T;
    readonly error?: unknown;
  } | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    const { signal } = controller;
    reading.current = controller;
    load(signal).then(
      (data) => {
        if (!signal.aborted) setLoaded({ load, data });
      },
      (error: unknown) => {
        if (!signal.aborted)
          setLoaded((last) =>
            last?.load === load && isTemporary(error)
              ? { ...last, error }
              : { load, error },
          );
      },
    );
    return () => controller.abort();
  }, [load, tick]);

  const current = loaded?.load === load ? loaded : null;
  return {
    data: current?.data,
    error: current?.error,
    reload: () => setTick((value) => value + 1),
    // For the answer to a write. A read that began before it is out of date.
    replace: (data: T) => {
      reading.current?.abort();
      setLoaded({ load, data });
    },
  };
}

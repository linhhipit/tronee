type PollingDocument = Pick<
  Document,
  'visibilityState' | 'addEventListener' | 'removeEventListener'
>;

const slowest = 60_000;

// Runs `load` now and then again after each interval, one at a time. A hidden tab
// asks nothing and catches up when it is shown. Failures slow it down. `load`
// answers false to stop for good.
export function startPolling(
  load: (signal: AbortSignal) => Promise<boolean>,
  interval: number,
  page: PollingDocument = document,
) {
  const controller = new AbortController();
  const { signal } = controller;
  let timer: ReturnType<typeof setTimeout> | undefined;
  let wait = interval;
  let running = false;
  let again = false;

  async function run() {
    clearTimeout(timer);
    if (signal.aborted) return;
    if (running) {
      again = true;
      return;
    }
    if (page.visibilityState === 'hidden') return;
    running = true;
    again = false;
    let more = true;
    try {
      more = await load(signal);
      wait = interval;
    } catch {
      wait = Math.min(wait * 2, slowest);
    }
    running = false;
    if (signal.aborted) return;
    if (!more) stop();
    else if (again) void run();
    else timer = setTimeout(() => void run(), wait);
  }
  const onVisibility = () => {
    if (page.visibilityState === 'hidden') clearTimeout(timer);
    else void run();
  };
  function stop() {
    controller.abort();
    clearTimeout(timer);
    page.removeEventListener('visibilitychange', onVisibility);
  }

  page.addEventListener('visibilitychange', onVisibility);
  void run();
  return { now: () => void run(), stop };
}

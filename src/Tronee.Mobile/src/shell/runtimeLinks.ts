export interface RuntimeLinking {
  getInitialURL(): Promise<string | null | undefined>;
  addEventListener(
    type: "url",
    listener: (event: { url: string }) => void,
  ): { remove(): void };
}

export function subscribeRuntimeLinks(
  linking: RuntimeLinking,
  capture: (url: string) => boolean,
  restore: () => Promise<void>,
) {
  let active = true;
  let receivedForegroundLink = false;
  const listener = linking.addEventListener("url", ({ url }) => {
    if (active && capture(url)) receivedForegroundLink = true;
  });
  const ready = Promise.all([
    linking.getInitialURL().catch(() => null),
    restore().catch(() => {}),
  ]).then(([url]) => {
    if (active && url && !receivedForegroundLink) capture(url);
  });
  return {
    ready,
    remove() {
      active = false;
      listener.remove();
    },
  };
}

export const hasFocus = (element: Element | null) =>
  element !== null && element === document.activeElement;

// A retry button goes away when the retry works, so the focus moves to the page.
export function leaveRetry(button: Element | null) {
  if (hasFocus(button)) document.querySelector<HTMLElement>('main')?.focus();
}

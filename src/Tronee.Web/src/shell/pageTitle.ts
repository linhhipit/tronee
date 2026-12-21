export const brandHomeAriaLabel = 'Tronee, về trang chủ';

export function formatPageTitle(
  pathname: string,
  heading?: string | null,
): string {
  if (pathname === '/') return 'Tronee';
  const label = heading?.trim() || 'Trang';
  return `${label}, Tronee`;
}

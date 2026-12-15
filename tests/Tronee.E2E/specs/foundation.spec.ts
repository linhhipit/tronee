import { AxeBuilder } from '@axe-core/playwright';
import { expect, test } from '@playwright/test';

test('neutral shell, dependency readiness and accessibility', async ({ page, request }, testInfo) => {
  const errors: string[] = [];
  page.on('pageerror', () => errors.push('pageerror'));
  page.on('console', message => { if (message.type() === 'error') errors.push('console error'); });
  await page.goto('/');
  await expect(page.getByRole('heading', { name: 'Tronee', exact: true })).toBeVisible();
  const liveness = page.waitForResponse(response =>
    new URL(response.url()).pathname === '/health/live' && response.request().method() === 'GET');
  const button = page.getByRole('button', { name: 'Kiểm tra kết nối' });
  await button.focus();
  await expect(button).toBeFocused();
  await page.keyboard.press('Enter');
  expect((await liveness).status()).toBe(200);
  await expect(page.getByRole('status')).toHaveText('API đang hoạt động.');
  expect((await request.get('/health/ready', { maxRedirects: 0 })).status()).toBe(200);
  const revision = await request.get('/_revision', { maxRedirects: 0 });
  expect(revision.status()).toBe(200);
  expect((await revision.text()).trim()).toBe(process.env.TRONEE_E2E_REVISION);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  const { violations } = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa', 'wcag21aa']).analyze();
  expect(violations.map(({ id }) => id)).toEqual([]);
  expect(errors).toEqual([]);
  await page.screenshot({ path: testInfo.outputPath('foundation.png') });
});

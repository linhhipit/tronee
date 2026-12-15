import { defineConfig, devices } from '@playwright/test';

export default defineConfig({
  testDir: './specs',
  globalSetup: './require-approved-testing.ts',
  forbidOnly: true,
  retries: 0,
  timeout: 30_000,
  outputDir: process.env.TRONEE_E2E_OUTPUT ?? 'test-results',
  use: {
    baseURL: process.env.TRONEE_WEB_ORIGIN,
    trace: 'off',
    video: 'off',
    launchOptions: {
      executablePath: process.env.TRONEE_CHROMIUM_EXECUTABLE,
      chromiumSandbox: true,
    },
  },
  projects: [
    { name: 'desktop', use: { ...devices['Desktop Chrome'] } },
    { name: 'mobile-web', use: { ...devices['Pixel 7'] } },
  ],
});

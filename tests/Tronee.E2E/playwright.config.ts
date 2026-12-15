import { defineConfig, devices } from '@playwright/test';
import requireApprovedTesting from './require-approved-testing.js';

const runApprovedBrowser = process.env.TRONEE_RUN_FOUNDATION_BROWSER === '1';
if (runApprovedBrowser) requireApprovedTesting();

export default defineConfig({
  testDir: './specs',
  globalSetup: runApprovedBrowser ? undefined : './require-approved-testing.ts',
  forbidOnly: true,
  retries: 0,
  timeout: 30_000,
  outputDir: runApprovedBrowser ? process.env.TRONEE_E2E_OUTPUT : 'test-results',
  use: {
    baseURL: process.env.TRONEE_WEB_ORIGIN,
    trace: 'off',
    video: 'off',
    launchOptions: {
      executablePath: runApprovedBrowser ? process.env.TRONEE_CHROMIUM_EXECUTABLE : undefined,
      chromiumSandbox: true,
    },
  },
  projects: [
    { name: 'desktop', use: { ...devices['Desktop Chrome'] } },
    { name: 'mobile-web', use: { ...devices['Pixel 7'] } },
  ],
});

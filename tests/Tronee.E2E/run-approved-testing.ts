import { spawnSync } from 'node:child_process';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';
import requireApprovedTesting from './require-approved-testing.ts';

if (process.argv.length !== 2) {
  throw new Error('The approved Testing runner accepts no Playwright command-line overrides.');
}

requireApprovedTesting(true);
const require = createRequire(import.meta.url);
const config = fileURLToPath(new URL('./playwright.config.ts', import.meta.url));
const result = spawnSync(process.execPath, [require.resolve('@playwright/test/cli'), 'test', '--config', config], {
  stdio: 'inherit',
});
if (result.error) throw result.error;
process.exitCode = result.status ?? 1;

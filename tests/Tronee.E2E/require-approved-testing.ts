import { createHash } from 'node:crypto';
import { readFileSync, realpathSync, statSync } from 'node:fs';
import { dirname, isAbsolute } from 'node:path';

export default function requireApprovedTesting() {
  const binary = process.env.TRONEE_CHROMIUM_EXECUTABLE;
  const hash = process.env.TRONEE_CHROMIUM_SHA256;
  const origin = process.env.TRONEE_WEB_ORIGIN;
  const output = process.env.TRONEE_E2E_OUTPUT;
  if (process.env.TRONEE_RUN_FOUNDATION_BROWSER !== '1' || !binary?.startsWith('/opt/tronee-browser/releases/') ||
      realpathSync(binary) !== binary || /(?:1208|1259)(?:\/|$)/.test(binary) ||
      !hash || !/^[a-f0-9]{64}$/.test(hash) || !origin || !output || !isAbsolute(output)) {
    throw new Error('The isolated Testing runner requires an approved browser, origin and evidence directory.');
  }
  for (let path = binary; path !== '/'; path = dirname(path)) {
    const metadata = statSync(path);
    if (metadata.uid !== 0 || (metadata.mode & 0o022) !== 0) {
      throw new Error('The approved browser path must be controlled by the administrator.');
    }
  }
  if (createHash('sha256').update(readFileSync(binary)).digest('hex') !== hash) {
    throw new Error('Browser digest mismatch.');
  }
  const url = new URL(origin);
  if (url.origin !== origin || !(url.protocol === 'https:' || (url.protocol === 'http:' && url.hostname === '127.0.0.1'))) {
    throw new Error('Use the approved HTTPS Testing origin or authorized IPv4 loopback.');
  }
}

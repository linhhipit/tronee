import { createHash } from 'node:crypto';
import { readFileSync, readdirSync, realpathSync, statSync } from 'node:fs';
import { dirname, isAbsolute, relative, sep } from 'node:path';
import { fileURLToPath } from 'node:url';

const approvalFile = '/etc/tronee-testing/foundation-browser.json';
const repository = fileURLToPath(new URL('../../', import.meta.url));

function requireRootOwned(path: string) {
  if (realpathSync(path) !== path || !statSync(path).isFile()) {
    throw new Error('Approval and browser paths must point to canonical regular files.');
  }
  for (let parent = path; parent !== '/'; parent = dirname(parent)) {
    const metadata = statSync(parent);
    if (metadata.uid !== 0 || (metadata.mode & 0o022) !== 0) {
      throw new Error('The approval and browser paths must be controlled by the administrator.');
    }
  }
}

export default function requireApprovedTesting() {
  const binary = process.env.TRONEE_CHROMIUM_EXECUTABLE;
  const hash = process.env.TRONEE_CHROMIUM_SHA256;
  const origin = process.env.TRONEE_WEB_ORIGIN;
  const output = process.env.TRONEE_E2E_OUTPUT;
  const revision = process.env.TRONEE_E2E_REVISION;
  if (process.env.TRONEE_RUN_FOUNDATION_BROWSER !== '1' || !binary?.startsWith('/opt/tronee-browser/releases/') ||
      /(?:1208|1259)(?:\/|$)/.test(binary) || !hash || !/^[a-f0-9]{64}$/.test(hash) ||
      !origin || !output || !isAbsolute(output) || !revision || !/^[a-f0-9]{40}$/.test(revision)) {
    throw new Error('The isolated Testing runner requires an approved browser, origin, evidence directory and revision.');
  }

  requireRootOwned(approvalFile);
  requireRootOwned(binary);
  const approval = JSON.parse(readFileSync(approvalFile, 'utf8'));
  if (!approval || approval.binary !== binary || approval.sha256 !== hash ||
      approval.origin !== origin || approval.evidenceDirectory !== output || approval.revision !== revision) {
    throw new Error('The Testing process configuration does not match the administrator approval.');
  }
  const canonicalOutput = realpathSync(output);
  const relation = relative(repository, canonicalOutput);
  if (canonicalOutput !== output || !statSync(output).isDirectory() || readdirSync(output).length !== 0 ||
      !(relation === '..' || relation.startsWith('..' + sep))) {
    throw new Error('The evidence directory must be empty, canonical and outside the product checkout.');
  }
  if (createHash('sha256').update(readFileSync(binary)).digest('hex') !== hash) {
    throw new Error('Browser digest mismatch.');
  }
  const url = new URL(origin);
  if (url.origin !== origin || !(url.protocol === 'https:' || (url.protocol === 'http:' && url.hostname === '127.0.0.1'))) {
    throw new Error('Use the approved HTTPS Testing origin or authorized IPv4 loopback.');
  }
}

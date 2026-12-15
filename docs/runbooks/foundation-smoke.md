# Foundation Smoke Test

Run locally with the pinned SDK and lockfiles using `bash scripts/verify-local.sh`. Record commit SHA, process exit codes, test counts, and exit/skip reasons. Build and synthetic fixtures establish local behavior only.

## Actual infrastructure

An administrator confirms six container health observations and image digests using the reviewed lifecycle procedure. App and fixture runners join only the intended private network with distinct project credentials. No Docker socket is mounted; database, Redis and Mailpit ports stay unpublished. An authorized Web/API proxy exposes a single loopback or approved private HTTPS origin. Keep outbox business flows and tables outside this smoke.

- PostgreSQL: use separate migrator and runtime roles and prove least privilege. On an isolated test database, verify SCRAM and perform synthetic operations in a dedicated test schema or transaction. Clean up only the recorded fixture and confirm it is absent from Development. Greenfield API contains no migration to apply.
- Redis: verify the scoped identity with expected prefix access and denied out-of-scope access. Run synthetic SET/GET/DEL and observe TTL using unique keys. Verify Development isolation and perform only the authorized Test persistence exercise.
- Mailpit: send a uniquely tagged synthetic message through the approved private SMTP route to an example.invalid address. Search the scoped Mailpit API by recipient, verify envelope and identifier and confirm absence in Development. The opt-in Mailpit case requires approved distinct primary and peer origins. Avoid dumping the message or the headers with credentials.

Run `npm --prefix tests/Tronee.E2E run test:list` without a browser. Actual execution needs `TRONEE_RUN_FOUNDATION_BROWSER=1`, an administrator-approved executable and digest, the approved Testing origin, exact product SHA and a fresh per-run path under an existing canonical evidence parent outside Git. The administrator must supply `/etc/tronee-testing/foundation-browser.json`, a root-owned regular file with no group or other write access. Its JSON keys are `binary`, `sha256`, `origin`, `evidenceDirectory` and `revision`, matching `TRONEE_CHROMIUM_EXECUTABLE`, `TRONEE_CHROMIUM_SHA256`, `TRONEE_WEB_ORIGIN`, `TRONEE_E2E_OUTPUT` and `TRONEE_E2E_REVISION`. The launcher rejects extra command-line arguments and starts Playwright with the fixed config. The parent must exist; leave the per-run child absent before launch so the runner can create it. The runner also checks the Web artifact's `/_revision`. Capture renderer sandbox evidence separately and run `npm --prefix tests/Tronee.E2E test`. Gate A covers sandbox, startup, accessibility and screenshots. WebM and FFmpeg stay off until Gate B. No Browser Gate is satisfied by static harness validation.

Android and iOS native evidence require the corresponding approved machines or free runner capacity. Metro bundles are JavaScript artifacts. Use simulator/emulator evidence without signing where supported.

## Observability

Record probe status and timestamps alongside process status and container health. Use the administrator-owned Compose health output and bounded application logs; inspect available RAM, swap and disk using `free -m`, `df -h` and approved service logs. Keep technical failure reasons and correlation IDs. Redact credentials, request bodies, customer data and connection URIs. Use configured container rotation and agree retention before deploying.

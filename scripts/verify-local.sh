#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname -- "$0")/.."
python3 scripts/check-repository.py
# Keep this default lane local and deterministic. Provider fixtures use the runbook.
unset TRONEE_RUN_POSTGRES_REDIS_FIXTURES TRONEE_RUN_MAILPIT_FIXTURE
dotnet tool restore
dotnet restore Tronee.slnx --locked-mode
dotnet build Tronee.slnx -c Release --no-restore
dotnet format Tronee.slnx --verify-no-changes --no-restore
dotnet test Tronee.slnx -c Release --no-build
for project in src/Tronee.Web src/Tronee.Mobile; do
  npm --prefix "$project" ci --ignore-scripts
  npm --prefix "$project" run lint
  npm --prefix "$project" run format:check
  npm --prefix "$project" run typecheck
  npm --prefix "$project" test
done
npm --prefix src/Tronee.Web run build
CI=1 EXPO_NO_TELEMETRY=1 npm --prefix src/Tronee.Mobile run bundle:android
CI=1 EXPO_NO_TELEMETRY=1 npm --prefix src/Tronee.Mobile run bundle:ios
PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD=1 npm --prefix tests/Tronee.E2E ci --ignore-scripts
npm --prefix tests/Tronee.E2E run typecheck
npm --prefix tests/Tronee.E2E run test:list

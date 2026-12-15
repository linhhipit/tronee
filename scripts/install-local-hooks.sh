#!/usr/bin/env bash
# Install the repository's staged-content gate in this clone only.
set -euo pipefail
cd "$(dirname -- "$0")/.."
git config --local core.hooksPath scripts/hooks

#!/usr/bin/env bash
# Install the staged-content gate and exclusions for this clone and its worktrees.
set -euo pipefail
cd "$(dirname -- "$0")/.."

if hooks_path=$(git config --get core.hooksPath); then
  if [[ "$hooks_path" != scripts/hooks ]]; then
    printf 'An existing core.hooksPath is configured. Add the repository check to that hook.\n' >&2
    exit 1
  fi
else
  rc=$?
  if [[ "$rc" != 1 ]]; then
    exit "$rc"
  fi
  default_hook=$(git rev-parse --git-path hooks/pre-commit)
  if [[ -e "$default_hook" || -L "$default_hook" ]]; then
    printf 'An existing pre-commit hook is installed. Add the repository check to that hook.\n' >&2
    exit 1
  fi
fi

python3 scripts/check-repository.py --install-local-excludes
git config --local core.hooksPath scripts/hooks

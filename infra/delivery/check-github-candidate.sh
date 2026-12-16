#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 3 || "$1" != linhhipit/tronee || ! "$2" =~ ^[0-9a-f]{40}$ ]]; then
    printf 'Expected the authorized repository, full candidate SHA and required workflow list.\n' >&2
    exit 2
fi

repo=$1
revision=$2
approved_workflows='ci.yml e2e.yml mobile-ci.yml security.yml'
if [[ "$3" != "$approved_workflows" ]]; then
    printf 'Expected the approved Development workflow list: %s\n' "$approved_workflows" >&2
    exit 2
fi
read -r -a workflows < <(printf '%s\n' "$approved_workflows")
[[ "$(gh api "repos/$repo/git/ref/heads/develop" --jq '.object.sha')" == "$revision" ]]

gh api --paginate "repos/$repo/commits/$revision/pulls" |
    jq -se --arg revision "$revision" --arg repo "$repo" '
        any(.[][]; .merged_at != null and .base.ref == "develop"
            and (.base.repo.full_name | ascii_downcase) == $repo and .merge_commit_sha == $revision)
    ' >/dev/null

for workflow in "${workflows[@]}"; do
    case "$workflow" in
        ci.yml) required_jobs='backend web' ;;
        e2e.yml) required_jobs='browser-harness' ;;
        mobile-ci.yml) required_jobs='mobile-javascript' ;;
        security.yml) required_jobs='security' ;;
    esac
    run_id=$(
        gh api --method GET "repos/$repo/actions/workflows/$workflow/runs" \
            -f branch=develop -f event=push -f head_sha="$revision" -F per_page=1 |
            jq -er --arg revision "$revision" --arg repo "$repo" '
                .workflow_runs[0] | select(.head_sha == $revision
                    and .head_branch == "develop" and .event == "push"
                    and (.head_repository.full_name | ascii_downcase) == $repo
                    and .status == "completed" and .conclusion == "success") | .id'
    )
    gh api --paginate "repos/$repo/actions/runs/$run_id/jobs?filter=latest" |
        jq -se --arg required_jobs "$required_jobs" '
            map(.jobs[]) as $jobs
            | all($jobs[]; .conclusion == "success")
              and all(($required_jobs | split(" ")[]); . as $name
                  | ([$jobs[] | select(.name == $name)] | length) == 1)
        ' >/dev/null || {
            printf 'Expected one successful result for each required job in %s run %s: %s\n' \
                "$workflow" "$run_id" "$required_jobs" >&2
            exit 1
        }
    printf 'Verified %s run %s at %s\n' "$workflow" "$run_id" "$revision"
done

[[ "$(gh api "repos/$repo/git/ref/heads/develop" --jq '.object.sha')" == "$revision" ]]

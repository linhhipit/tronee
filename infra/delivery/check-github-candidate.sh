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
            and (.base.repo.full_name | ascii_downcase) == $repo and .merge_commit_sha == $revision
            and ((.head.repo.full_name // "") | ascii_downcase) == $repo)
    ' >/dev/null

for workflow in "${workflows[@]}"; do
    case "$workflow" in
        ci.yml) required_jobs='backend web' ;;
        e2e.yml) required_jobs='browser-harness' ;;
        mobile-ci.yml) required_jobs='mobile-javascript' ;;
        security.yml) required_jobs='security' ;;
    esac
    if ! run=$(
        gh api --method GET "repos/$repo/actions/workflows/$workflow/runs" \
            -f branch=develop -f event=push -f head_sha="$revision" -F per_page=1 |
            jq -er --arg revision "$revision" --arg repo "$repo" '
                .workflow_runs[0] | select(.head_sha == $revision
                    and .head_branch == "develop" and .event == "push"
                    and (.head_repository.full_name | ascii_downcase) == $repo
                    and .status == "completed" and .conclusion == "success")
                | [.id, .run_attempt] | select(all(.[]; type == "number")) | @tsv'
    ); then
        printf 'Expected a completed successful push run with a numeric ID and attempt for %s.\n' "$workflow" >&2
        exit 1
    fi
    IFS=$'\t' read -r run_id run_attempt < <(printf '%s\n' "$run")
    if [[ ! "$run_id" =~ ^[1-9][0-9]*$ || ! "$run_attempt" =~ ^[1-9][0-9]*$ ]]; then
        printf 'Invalid run ID or attempt for %s.\n' "$workflow" >&2
        exit 1
    fi
    # The attempt-scoped endpoint binds jobs even when they omit run_attempt.
    gh api --paginate "repos/$repo/actions/runs/$run_id/attempts/$run_attempt/jobs" |
        jq -se --arg required_jobs "$required_jobs" --arg revision "$revision" \
            --argjson run_id "$run_id" --argjson run_attempt "$run_attempt" '
            map(.jobs[]) as $jobs
            | all($jobs[]; .status == "completed" and .conclusion == "success"
                  and .head_sha == $revision and .run_id == $run_id
                  and (if has("run_attempt") then .run_attempt == $run_attempt else true end))
              and all(($required_jobs | split(" ")[]); . as $name
                  | [$jobs[] | select(.name == $name)] as $matching
                  | ($matching | length) == 1
                    and ($matching[0].steps | type) == "array"
                    and ([$matching[0].steps[] | select(.name == "Verify and record checked-out SHA")]
                         | length == 1 and .[0].status == "completed" and .[0].conclusion == "success"))
        ' >/dev/null || {
            printf 'Expected one successful result and checkout step for each required job in %s run %s attempt %s: %s\n' \
                "$workflow" "$run_id" "$run_attempt" "$required_jobs" >&2
            exit 1
        }
    printf 'Verified %s run %s attempt %s at %s\n' "$workflow" "$run_id" "$run_attempt" "$revision"
done

[[ "$(gh api "repos/$repo/git/ref/heads/develop" --jq '.object.sha')" == "$revision" ]]

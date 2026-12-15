#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 3 || "$1" != linhhipit/tronee || ! "$2" =~ ^[0-9a-f]{40}$ ]]; then
    printf 'Expected the authorized repository, full candidate SHA and required workflow list.\n' >&2
    exit 2
fi

repo=$1
revision=$2
read -r -a workflows < <(printf '%s\n' "$3")
if [[ ! " ${workflows[*]} " =~ [[:space:]]ci\.yml[[:space:]] ]]; then
    printf 'The approved workflow list must include ci.yml.\n' >&2
    exit 2
fi
[[ "$(gh api "repos/$repo/git/ref/heads/develop" --jq '.object.sha')" == "$revision" ]]

gh api --paginate "repos/$repo/commits/$revision/pulls" |
    jq -se --arg revision "$revision" --arg repo "$repo" '
        any(.[][]; .merged_at != null and .base.ref == "develop"
            and (.base.repo.full_name | ascii_downcase) == $repo and .merge_commit_sha == $revision)
    ' >/dev/null

for workflow in "${workflows[@]}"; do
    [[ "$workflow" =~ ^[a-z0-9-]+\.ya?ml$ ]]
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
        jq -se 'map(.jobs[]) | length > 0 and all(.[]; .conclusion == "success")' >/dev/null
    printf 'Verified %s run %s at %s\n' "$workflow" "$run_id" "$revision"
done

[[ "$(gh api "repos/$repo/git/ref/heads/develop" --jq '.object.sha')" == "$revision" ]]

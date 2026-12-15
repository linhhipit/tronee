#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 2 || ! "$1" =~ ^[0-9a-f]{40}$ ]]; then
    printf 'Usage: %s FULL_GIT_SHA NEW_OUTPUT_DIRECTORY\n' "$0" >&2
    exit 2
fi

revision=$1
output=$(realpath -m -- "$2")
repo=$(git -C "$(dirname -- "$0")" rev-parse --show-toplevel)
[[ "$(git -C "$repo" rev-parse --verify "$revision^{commit}")" == "$revision" ]]
if [[ "$output" == "$repo" || "$output" == "$repo/"* || -e "$output" ]]; then
    printf 'Output must be a new path outside the source checkout.\n' >&2
    exit 2
fi
umask 077
staging=$(mktemp -d -- "$(dirname -- "$output")/.tronee-release.XXXXXXXX")
trap 'rm -rf -- "$staging"' EXIT
mkdir "$staging/source" "$staging/release"
git -C "$repo" archive "$revision" | tar -xf - -C "$staging/source"
source_epoch=$(git -C "$repo" show -s --format=%ct "$revision")

for service in api web; do
    docker buildx build \
        --platform linux/amd64 \
        --build-arg "REVISION=$revision" \
        --build-arg "SOURCE_DATE_EPOCH=$source_epoch" \
        --provenance=false --sbom=false \
        --file "$staging/source/infra/app/$service.Dockerfile" \
        --output "type=oci,dest=$staging/release/$service.oci.tar,rewrite-timestamp=true" \
        "$staging/source"
done

python3 "$staging/source/infra/delivery/release.py" from-archives \
    "$staging/release" "$revision" > "$staging/release/release.json"
mv -T --no-clobber -- "$staging/release" "$output"
if [[ -d "$staging/release" ]]; then
    printf 'Release output already exists.\n' >&2
    exit 1
fi
printf 'Prepared %s in %s\n' "$revision" "$output"

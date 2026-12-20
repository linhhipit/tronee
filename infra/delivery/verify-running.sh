#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 2 ]]; then
    printf 'Usage: %s RELEASE_JSON EXPECTED_SHA\n' "$0" >&2
    exit 2
fi

delivery_dir=$(cd -- "$(dirname -- "$0")" && pwd)
manifest=$(python3 "$delivery_dir/release.py" select "$1" "$2")
app_dir="$delivery_dir/../app"
compose=(docker compose -p tronee-dev-apps
    -f "$app_dir/compose.yaml"
    -f "$app_dir/compose.dev.yaml"
    -f /etc/tronee-apps/development/apps-tls.yaml)

export TRONEE_API_IMAGE TRONEE_WEB_IMAGE
TRONEE_API_IMAGE=$(printf '%s' "$manifest" | jq -er '.images.api')
TRONEE_WEB_IMAGE=$(printf '%s' "$manifest" | jq -er '.images.web')
for service in api web; do
    id=$("${compose[@]}" ps -q "$service")
    [[ "$id" =~ ^[a-f0-9]{64}$ ]]
    expected_image=$(printf '%s' "$manifest" | jq -er --arg service "$service" '.images[$service]')
    image_id=$(docker inspect --type=container --format '{{.Image}}' "$id")
    docker image inspect --format '{{json .RepoDigests}}' "$image_id" |
        jq -e --arg image "$expected_image" 'index($image) != null' >/dev/null
    revision=$(docker image inspect --format '{{index .Config.Labels "org.opencontainers.image.revision"}}' "$image_id")
    [[ "$revision" == "$2" ]]
    [[ "$(docker inspect --type=container --format '{{.State.Health.Status}}' "$id")" == healthy ]]
    if [[ "$service" == api ]]; then
        ca_mount=$(docker inspect --type=container --format \
            '{{range .Mounts}}{{if eq .Destination "/run/tronee/dev-ca.crt"}}{{println .Type .Source .RW}}{{end}}{{end}}' "$id")
        if [[ "$ca_mount" != 'bind /etc/tronee-apps/development/dev-ca.crt false' ]]; then
            printf 'API requires the approved read-only Development CA bind mount.\n' >&2
            exit 1
        fi
    fi
    printf '%s healthy %s %s\n' "$service" "$revision" "$expected_image"
done

probe=("${compose[@]}" exec -T web wget -T 6 -q -O)
origin=http://127.0.0.1:8080
"${probe[@]}" /dev/null "$origin/"
probe_health() {
    "${probe[@]}" - "$origin/health/$1" | jq -se 'length == 1 and .[0].status == "healthy"' >/dev/null 2>&1
}
if ! probe_health live; then
    printf 'API liveness failed from the Development Web container.\n' >&2
    exit 1
fi
if ! probe_health ready; then
    printf 'API readiness failed from the Development Web container.\n' >&2
    exit 1
fi
"${probe[@]}" /dev/null "$origin/thong-bao"
[[ "$("${probe[@]}" - "$origin/_revision")" == "$2" ]]
printf 'Development CA mount, Web routes, API liveness, API readiness and Web revision verified.\n'

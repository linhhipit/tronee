# Development deployment

Development delivery starts from an approved PR merged into `develop` and
successful required checks for its exact integrated commit. The prepared
workflow is opt-in and only builds and validates OCI archives on the Actions
runner. The release operator retains the approved local archives and manifests.
The VPS administrator controls the application rollout and recovery. Remote
activation, publication, registry access, host changes, and deployment require
Product Owner approval.

## Infrastructure and access

| Environment | Phase 4 project | Application project | API data network |
| --- | --- | --- | --- |
| Development | `tronee-dev` | `tronee-dev-apps` | `tronee-dev_private` |
| Testing | `tronee-test` | `tronee-test-apps` | `tronee-test_private` |

Each Phase 4 project owns PostgreSQL, Redis, Mailpit, and its own volumes and
credentials. Use the deployed configuration managed by the administrator.
The [Phase 4 reference](../../infra/phase4/README.md) preserves checksummed
blueprint files for review and recovery. In the base configuration, the API joins its environment's data
network and the application's internal bridge. Web joins only the application
bridge. Nginx serves the Web build and proxies the API health routes and every
`/api` path on the same origin. The application Compose files publish zero host ports.

The optional Development overlay adds four networks. None changes the
application or data network membership of PostgreSQL, Redis or Mailpit.

| Network | Members | Purpose |
| --- | --- | --- |
| `r2_api`, internal | API, `r2-egress` | The API's only route to object storage (D57-172). It has no general Internet route. |
| `r2_egress`, outbound | `r2-egress` | Forwards TLS for the one approved R2 hostname. PostgreSQL and Redis stay without egress. |
| `tronee-dev_cloudflare_ingress`, internal | Web, `cloudflared` | Tunnel ingress reaches only Web. `cloudflared` joins neither the application nor the data network (D57-175). |
| `mail_ingress`, internal, optional | `mail-viewer`, `cloudflared` | Separate ingress for the read-only mail page. Only `mail-viewer` also joins the data network (D57-176). |

`cloudflared` runs in its own project, `tronee-dev-tunnel`, with a separate
outbound network. See the [Development HTTPS runbook](dev-cloudflare-access.md).

The administrator verifies preexisting data network names, `internal` isolation,
IPv4 gateway mode `isolated`, IPv6 disabled, the correct service DNS aliases, and
the absence of published ports for PostgreSQL, Redis and Mailpit. Use `postgres`
and `redis` inside the API network, and `mailpit:1025` for approved synthetic mail.
Host processes cannot resolve these service names. The built-in smoke check
uses the Web container. A future runner or loopback origin requires separate
authorization. For a runner, have the administrator attach only the reviewed
workload to the environment-specific network it needs. For operator Web access,
have the administrator review a Web-only loopback override, an access method,
and distinct unused ports per environment. Verify negative connectivity from
the other environment and an unauthorized host before using either method.

Keep the reviewed application Compose files and release verifier under the
administrator's control. The administrator provides a separate root-owned,
mode `0600` API environment file per project. Use Compose's raw `KEY=value`
format without shell quoting or variable expansion. Supply
`ConnectionStrings__Postgres` and `ConnectionStrings__Redis` using distinct
runtime credentials. To deliver mail to Mailpit, set `Email__Mode=Smtp`,
`Email__From` to one plain sender address, `Smtp__Host=mailpit`,
`Smtp__Port=1025`, `Smtp__Security=None` and `Notifications__WebOrigin` to the
environment's HTTPS Web origin. Without `Email__Mode`, mail stays queued. A
missing setting stops API startup and is named in the error. Use
`Smtp__Security=None` only for Mailpit on the isolated data network.
Maintain separate PostgreSQL migration and runtime roles and a restricted
Redis ACL identity. Neither service's Phase 4 bootstrap identity is the app's
runtime account. The API defaults PostgreSQL to `SSL Mode=VerifyFull`. Verify
the approved TLS configuration and trust against the actual service. Development
requires PostgreSQL `SSL Mode=VerifyFull` and Redis TLS with its restricted ACL
identity. The administrator provides the Development-only overlay
`/etc/tronee-apps/development/apps-tls.yaml`, which bind-mounts
`/etc/tronee-apps/development/dev-ca.crt` at `/run/tronee/dev-ca.crt` in the API
container read-only. Set `SSL_CERT_FILE` and the PostgreSQL `Root Certificate`
in the Development API configuration to that container path. Testing uses
`compose.yaml` and `compose.test.yaml` with its own settings. The copied Phase 4
blueprint does not configure PostgreSQL TLS. Any Testing plaintext exception
on the isolated network requires an explicit decision by the authorized owner.
Verify the PostgreSQL and Redis settings before deployment.

Use the administrator's existing access for the first approved rollout. GitHub
Actions has no VPS credentials. To automate the handoff later, use a dedicated
Development-only identity that can submit a full SHA to a reviewed, fixed
administrator entry point. Resolve the SHA against an administrator-owned
allowlist of approved manifests and keep the queue, Compose files, configuration
and Docker operations under administrator control. The interface accepts no
arbitrary commands, image repositories, Compose flags, paths, environment,
mounts or network names. Authenticate the request and keep one rollout in
flight. Preserve Docker socket, sudo, firewall and AppArmor restrictions.

## Client address for Identity rate limits

On every `/api` path, Nginx replaces the incoming address and
scheme headers with its observed peer and local scheme. The API accepts a
single forwarded hop from configured proxies only. With an empty allowlist
the API ignores forwarded headers. Until an operator configures forwarding,
all Identity writes through the same Web peer share its 40-request quota per
minute.

1. Obtain approval for a stable Web peer address in the target environment.
   Use fixed IPAM or another approved way to keep the address stable across
   container replacements. If the approved plan changes IPAM, a bridge
   recreation can interrupt service. Schedule that work under the rollout
   lock and preserve the external data network and volumes.
2. Set `ForwardedHeaders__KnownProxies__0` in the environment-specific API
   configuration to the stable Web peer address that the API observes. Leave
   `ASPNETCORE_FORWARDEDHEADERS_ENABLED` unset. Apply and verify the approved
   Web address and API configuration together.
3. Verify that direct requests cannot change quota by supplying forwarding
   headers. Send requests from two distinct clients through the trusted path
   and verify that each has its own Identity write quota.

If another ingress sits before Web, document the peers and TLS termination.
Configure that ingress to overwrite client-supplied forwarding headers and
configure Web to recover the client address only from named, trusted ingress
peers. Verify how Web receives the effective scheme if TLS terminates at the
ingress. Keep the API allowlist scoped to its immediate Web peer and the hop
limit at one. The stock Web configuration forwards the ingress address and
the Web connection's scheme in this topology. Run the quota checks over the
approved ingress path before enabling per-client forwarding there. For the
approved Development Cloudflare Tunnel, Cloudflare Access, fixed IPAM and R2
egress overlay (`infra/app/compose.dev-cloudflare.yaml`), follow
[Development HTTPS, Cloudflare Access, IPAM và đường ra R2](dev-cloudflare-access.md).

## Optional Android App Links on Development

Use this override only after approval of an isolated Development HTTPS
hostname reachable by the Android verifier, with a trusted certificate and no
redirect or authentication challenge on the association request. The ingress
must preserve the approved hostname in the upstream Host header, without a
port suffix. Keep the ingress restricted to approved Development access and
do not route production or Testing through this override.

Create an administrator-owned directory with read access for the Web container.
Put a single map entry of the form `<approved-hostname> 1;` in
`hosts/dev.conf`, using the DNS hostname without a scheme or wildcard. Put
the Digital Asset Links statement array in `web/.well-known/assetlinks.json`.
Use relation `delegate_permission/common.handle_all_urls`, namespace
`android_app`, package `vn.tronee.development`, and SHA-256 fingerprints
verified against the certificates of the authorized Development APKs. Keep
signing keys outside this directory. Before registering Android App Links,
verify that the Mobile app can receive and authorize the HTTPS routes on the
same hostname. Until that integration is ready, deliver these links through Web.

Set `TRONEE_DEV_APP_LINKS_DIR` to the absolute directory path and append
`-f infra/app/compose.dev-app-links.yaml` to the approved Development Compose
file list. The override mounts the statement data and the two Nginx fragments
read-only. Without it, the shared Web config uses its existing SPA and proxy
routes, including the normal SPA response at `/.well-known/assetlinks.json`.
Hold the Development rollout lock and use the same file list for validation and
application. Before enabling links, confirm HTTPS 200 with
`application/json` for `/.well-known/assetlinks.json`, content matching the
APK signer, and 404 on the overlay when the request host is outside the
allowlist or the file is absent. Verify that other projects have no statement.
Also check Web fallback on the link routes. To remove the association, apply
the approved Web configuration using the original Development Compose file list.

## Prepare a candidate

1. Verify the authorized merge into `develop`. Where server enforcement is unavailable, retain the Maintainer approval. Record the PR, independent exact-head review receipt, approved check set including workflow file identities, squash SHA and
   required checks on the final PR SHA, then verify all required CI runs on the
   integrated SHA. Use the current `develop` head as the release candidate.
2. Once approved, the repository owner can place the workflow on the default
   branch so GitHub permits manual dispatch and set
   `TRONEE_DEV_RELEASE_PREPARATION=true`. The gate requires successful
   `develop` push runs and jobs for `ci.yml`, `e2e.yml`, `mobile-ci.yml`, and
   `security.yml`. Keep the workflow list aligned with the approved checks.
   Dispatch from `develop` with the full SHA. The gate checks the dispatch SHA,
   current branch head, associated merged PR, and the latest matching
   successful push run from the same repository for each configured workflow.
   The runner records the SHA and both manifest digests in its job summary. OCI
   archives remain on the temporary runner. A later local build is a separate artifact: approve and record the digest pair of the exact archives that will be published, rather than using the summary as build provenance. [GitHub manual workflow runs](https://docs.github.com/en/actions/managing-workflow-runs-and-deployments/managing-workflow-runs/manually-running-a-workflow)
3. On an authorized, isolated build machine with a Buildx OCI-capable builder,
   run the same build locally from a reviewed checkout. Use the BuildKit pin in
   [the workflow](../../.github/workflows/deploy-dev.yml). The Docker build
   context comes from `git archive` for the exact commit. The API uses locked
   restore and Web uses `npm ci`. Both images target linux/amd64 with pinned base
   digests. The manifest validator checks each archive's image manifest,
   config, layers, platform and OCI revision label.

   ```bash
   bash infra/delivery/prepare.sh "$revision" "$output_dir"
   python3 infra/delivery/release.py select "$output_dir/release.json" "$revision"
   ```

4. Record the two approved digest references and archive checksums. Retain the
   OCI archives and trusted release manifest in controlled storage. For an
   approved GHCR handoff, use a reviewed OCI copy tool with digest preservation
   (for example Skopeo's `copy --preserve-digests` from `oci-archive:` to
   `docker://`). The discovery tag is the full commit SHA. Verify each digest
   against the manifest by registry inspection before allowing the reference.
   If the archive or registry yields a different digest, halt. Use a
   write-scoped identity for publication and package-read-only access for the
   VPS administrator. Keep credentials out of arguments and logs.

GitHub currently documents GHCR image storage and bandwidth as free. Actions
usage for the private repository depends on the owner's included compute and
storage allowance and spending limits. The owner must confirm private package
access, current quota and zero overage before activation. Use standard GitHub
runners and the existing VPS.

- [GitHub Packages billing](https://docs.github.com/en/billing/concepts/product-billing/github-packages)
- [GitHub Actions billing](https://docs.github.com/en/billing/concepts/product-billing/github-actions)

## Approved administrator rollout

Before acquiring the deployment lock, confirm environment, release approval,
exact SHA, both retrieved digests, disk space and existing service health.
For an update, verify a known-good prior release. For the first rollout,
approve the stop-only fallback. Future migrations run through a separately approved
migration identity and procedure. The application startup and rollback do not
run database migrations. Confirm the compatibility of both releases with the
active schema and configuration.

### First approved Development rollout

Use an interactive terminal on `tronee-dev` and a trusted, administrator-owned
checkout. For the first rollout run the entry point below directly. It acquires
the shared bootstrap lock internally. Do not start a locked shell or run the
Compose update block for this step.

Verify the integrated PR and the five successful push job IDs on its exact
`develop` revision in GitHub. Check both approved local images by digest,
including the revision label. Docker may omit the optional image
`Config.Volumes` key. An absent key, null or an empty map is acceptable.
Reject any declared image volume. The API still requires the read-only CA bind
mount from the TLS overlay.

Keep the approved manifest and `first-approval.json` in one fixed root-owned
directory with mode 0700. Protect both files against non-root writes. In the
approval file set `operator` to the administrator login, `pr` to the positive
PR number, `checks` to the five distinct numeric job IDs, and `release` to the
entire approved manifest object. Set `approved_manifest` and `revision` in
the terminal to the verified manifest path and full commit SHA.

```bash
/usr/bin/python3 -IB infra/delivery/first-dev.py development "$approved_manifest" "$revision"
```

Accept only exit 0 together with matching `current/manifest.json` and
`current/receipt.json`. If interrupted or unsuccessful, reconcile both
container IDs, daemon activity, `current` and `.first-pending` under the shared
lock before deciding on recovery. A delayed start may complete after an initial
stopped readback. Preserve existing evidence and do not retry automatically.
Check application connectivity and browser smoke separately.

### Development updates and rollback

The Product Owner performs these Development administrator steps from a
reviewed administrator-owned checkout on the authorized VPS. Use a root-owned,
access-restricted release directory. Use
`flock -n /run/tronee-dev-bootstrap.lock bash -i` from the administrator's
terminal. This is the shared lock for Development data bootstrap, TLS
maintenance and application rollout. If acquisition fails, stop. Hold the lock
through configuration, rollout, verification, receipt handling and any
rollback. Keep shell tracing off. Use `config --quiet` and keep resolved
Compose configuration, API environment values and credentials out of output
and receipts.

In the locked shell, set `approved_manifest` and `revision` to the approved
values and run the block below. The subshell stops on failure and leaves the
administrator in the locked shell to handle the outcome.

> [!IMPORTANT]
> **When the Development Cloudflare/IPAM/R2 overlay is active**
> (`/etc/tronee-apps/development/edge.env` is present or `r2-egress` is running
> in `tronee-dev-apps`), apply updates **only** through this update procedure
> (`infra/delivery/first-dev.py` remains unchanged for the initial base rollout
> and refuses to run when containers already exist). **Every** Development
> update and application rollback MUST load `/etc/tronee-apps/development/edge.env`
> and append `-f infra/app/compose.dev-cloudflare.yaml` (and
> `-f infra/app/compose.dev-app-links.yaml` if App Links is also active) to
> `dev=(...)`, then bring up `r2-egress api web` and re-verify that Web's IP on
> `tronee-dev-apps_application` matches `TRONEE_DEV_WEB_IP`. Because
> `cloudflared` runs in the separate Compose project `tronee-dev-tunnel`
> (`infra/app/compose.dev-tunnel.yaml`), updating `tronee-dev-apps` does **not**
> stop or recreate the tunnel. Running the 3-file base block alone while the
> overlay is active would recreate `web` and `api` without
> `tronee-dev_cloudflare_ingress`, `r2_api`, or Web's fixed IP, breaking
> Cloudflare Tunnel access, R2 egress and `ForwardedHeaders__KnownProxies__0`.
> `infra/delivery/verify-running.sh` continues to run unmodified while the
> overlay is active. See
> [Development HTTPS, Cloudflare Access, IPAM và đường ra R2](dev-cloudflare-access.md).

```bash
(
    set +x
    set -euo pipefail
    release=$(python3 infra/delivery/release.py select "$approved_manifest" "$revision")
    export TRONEE_API_ENV_FILE=/etc/tronee-apps/development/api.env
    TRONEE_API_IMAGE=$(printf '%s' "$release" | jq -er '.images.api')
    TRONEE_WEB_IMAGE=$(printf '%s' "$release" | jq -er '.images.web')
    export TRONEE_API_IMAGE TRONEE_WEB_IMAGE
    dev=(docker compose -p tronee-dev-apps
        -f infra/app/compose.yaml
        -f infra/app/compose.dev.yaml
        -f /etc/tronee-apps/development/apps-tls.yaml)
    services=(api web)
    if [ -f /etc/tronee-apps/development/edge.env ]; then
        set -a
        # shellcheck disable=SC1091
        . /etc/tronee-apps/development/edge.env
        set +a
        dev+=(-f infra/app/compose.dev-cloudflare.yaml)
        services=(r2-egress api web)
    fi
    "${dev[@]}" config --quiet
    "${dev[@]}" pull "${services[@]}"
    "${dev[@]}" up --detach --wait --wait-timeout 120 --no-build --pull never "${services[@]}"
    if [ -f /etc/tronee-apps/development/edge.env ]; then
        web_ip=$(docker inspect --format '{{(index .NetworkSettings.Networks "tronee-dev-apps_application").IPAddress}}' \
            "$("${dev[@]}" ps -q web)")
        test "$web_ip" = "$TRONEE_DEV_WEB_IP"
    fi
    bash infra/delivery/verify-running.sh "$approved_manifest" "$revision"
)
```

Keep the exact active Compose file list (including
`infra/app/compose.dev-cloudflare.yaml` whenever the overlay is enabled) in the
same order for quiet validation, updates, application rollbacks and verification.

The verifier matches each running image's registry digest and OCI revision
label, checks both Compose health states and requires the read-only CA bind
mount on the API. It probes `/`, `/health/live`, `/health/ready`,
`/thong-bao` and `/_revision` from the Web container on the same Nginx origin.
Each health endpoint must return a single JSON response with `status` set to
`healthy`. Readiness requires successful
PostgreSQL and Redis checks from the API. The `/thong-bao` probe checks delivery
of the Web route. Record each probe result and record application connectivity
and browser smoke separately.

Record time, administrator, PR and check run IDs, exact SHA, both expected and
observed digests, and probe outcome. After a successful check, atomically
replace the current manifest in the operator's release directory while
retaining the last healthy manifest and both archived images. Preserve additional
known-good releases within the approved resource budget. On failure, preserve
the old receipt and record the failing phase and observed runtime revision.
Follow [application rollback](recovery.md#application-rollback) under the same
lock. Use this reviewed procedure with the approved, TLS-compatible rollback
manifest and revision. Keep the base, Development and TLS files in the same
order for quiet validation, rollback and verification. If the TLS overlay is
unavailable or verification fails, stop and escalate before release handoff.

## Diagnose a failure

Only the authorized administrator runs VPS diagnostics. Start with project-scoped
`docker compose ps` and `docker compose logs --since 10m --tail 100 api web`
using the same file and project arguments. Compare `/health/live` with
`/health/ready`. A reachable process with failing readiness calls for a check of
database authentication and Redis connectivity from the same network. The API
logs structured route, trace ID, status and elapsed time. Nginx access logs
include method, status and elapsed time. Capture timestamps and sanitized trace
IDs. Avoid full environment dumps, raw request data and dependency credentials.
Observe memory, swap and disk with `free -h`, `df -h` and scoped
`docker stats --no-stream` for the affected container IDs. Escalate disk, memory
or dependency pressure before restarting unrelated services. Compose rotates
app JSON logs at 10 MB with three files per container.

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
blueprint files for review and recovery. The API joins its environment's data
network and the application's internal bridge. Web joins only the application
bridge. Nginx serves the Web build and proxies the two API health routes on the
same origin. The application Compose files publish zero host ports.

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
runtime credentials. Use `Smtp__Host=mailpit` and `Smtp__Port=1025` when testing
mail. Maintain separate PostgreSQL migration and runtime roles and a restricted
Redis ACL identity. Neither service's Phase 4 bootstrap identity is the app's
runtime account. The API defaults PostgreSQL to `SSL Mode=VerifyFull`. Verify
the approved TLS configuration and trust against the actual service. The copied
Phase 4 blueprint does not configure PostgreSQL TLS, so any isolated-network
plaintext exception must be an explicit environment decision by the authorized
owner. Verify the PostgreSQL and Redis settings before deployment.

Use the administrator's existing access for the first approved rollout. GitHub
Actions has no VPS credentials. To automate the handoff later, use a dedicated
Development-only identity that can submit a full SHA to a reviewed, fixed
administrator entry point. Resolve the SHA against an administrator-owned
allowlist of approved manifests and keep the queue, Compose files, configuration
and Docker operations under administrator control. The interface accepts no
arbitrary commands, image repositories, Compose flags, paths, environment,
mounts or network names. Authenticate the request and keep one rollout in
flight. Preserve Docker socket, sudo, firewall and AppArmor restrictions.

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
   current branch head, associated same-repository merged PR, and the latest
   matching successful push run from the same repository for each configured
   workflow. It queries jobs for the selected run attempt, verifies their
   candidate SHA and run ID, and requires each expected job to have a successful
   `Verify and record checked-out SHA` step. The separate P3 checkout-proof
   verifier validates the `tronee-checkout-v2` record in the job log.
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
runners and the existing VPS. [GitHub Packages billing](https://docs.github.com/en/billing/concepts/product-billing/github-packages)
· [GitHub Actions billing](https://docs.github.com/en/billing/concepts/product-billing/github-actions)

## Approved administrator rollout

Before acquiring the deployment lock, confirm environment, release approval,
exact SHA, both retrieved digests, disk space, existing service health and a
verified known-good prior release. The first rollout needs an approved
stop-only fallback. Future migrations run through a separately approved
migration identity and procedure. The application startup and rollback do not
run database migrations. Confirm the compatibility of both releases with the
active schema and configuration.

Run from a reviewed administrator-owned checkout on the authorized VPS. Use a
root-owned, access-restricted release directory. Hold an exclusive file lock
there across rollout, verification, and receipt handling. Use
`flock -n /path/to/release-state/development.lock bash` from the administrator's
terminal, then run the following in that shell with the approved values for
`approved_manifest` and `revision`. Retain the lock until the outcome is recorded.

```bash
set -euo pipefail
release=$(python3 infra/delivery/release.py select "$approved_manifest" "$revision")
export TRONEE_API_ENV_FILE=/etc/tronee-apps/development/api.env
TRONEE_API_IMAGE=$(printf '%s' "$release" | jq -er '.images.api')
TRONEE_WEB_IMAGE=$(printf '%s' "$release" | jq -er '.images.web')
export TRONEE_API_IMAGE TRONEE_WEB_IMAGE
dev=(docker compose -p tronee-dev-apps -f infra/app/compose.yaml -f infra/app/compose.dev.yaml)
"${dev[@]}" config --quiet
"${dev[@]}" pull api web
"${dev[@]}" up --detach --wait --wait-timeout 120 --no-build --pull never api web
bash infra/delivery/verify-running.sh "$approved_manifest" "$revision"
```

The verifier matches each running image's registry digest and OCI revision
label, checks both Compose health states, then probes Web, API liveness, API
readiness and the running Web revision over the same Nginx origin.
Record time, administrator, PR and check run IDs, exact SHA, both expected and
observed digests, and probe outcome. After a successful check, atomically
replace the current manifest in the operator's release directory while
retaining the last healthy manifest and both archived images. Preserve additional
known-good releases within the approved resource budget. On failure, preserve
the old receipt and record the failing phase and observed runtime revision.
Follow [application rollback](recovery.md#application-rollback).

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

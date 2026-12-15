# Phase 4.12 infrastructure reference

These files are byte-for-byte copies of the reviewed Phase 4.12
`docs/phase-4.12/compose.yaml` and `docs/phase-4.12/nginx.conf` blueprint.
The Phase 4.12 operations README published the checksums in `SHA256SUMS`.
Run `(cd infra/phase4 && sha256sum -c SHA256SUMS)` to verify the copies.
The existing administrator-managed stack is the runtime source of truth.

Use distinct `tronee-dev` and `tronee-test` projects with separate private
networks, database credentials, Redis ACLs, Mailpit instances, and volumes.
The Phase 4 `ingress` profile is optional and serves only the blueprint's
Nginx health endpoint. See the [deployment runbook](../../docs/runbooks/deployment.md)
for the application service topology.

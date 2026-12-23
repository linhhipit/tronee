# Development and Testing recovery

The VPS administrator owns backups and performs restores. The database owner
approves recovery points and validates restored data. The release operator owns
release manifests and archive records. Keep separate Development and Testing
backup directories on approved storage outside the repository. Preserve owner-only
access, encryption where required, a dated checksum manifest, and the matching
tool version and environment. Keep a recent verified backup and a prior known-good
generation within the existing disk budget. The owner sets retention against the
agreed recovery window. Loss of the VPS can also lose same-disk backups.

## Application rollback

Keep the last verified release manifests and images by digest. To rehearse
selection locally, give the planner the current and last verified manifests
and their independently known SHAs. This checks the manifest schema, exact
revisions, permitted repositories and digest syntax, then prints the target.
It has no Docker or registry dependency.

```bash
python3 infra/delivery/release.py plan-rollback \
  "$current_manifest" "$known_good_manifest" "$current_sha" "$target_sha"
```

For an authorized rollback, hold the Development deployment lock and first
capture the running revisions and health. If a candidate failed before receipt
promotion, pick the last verified healthy receipt as the rollback target.
Confirm target digest availability and compatibility with the active database
schema and configuration. Use the [administrator rollout](deployment.md#approved-administrator-rollout)
with the target manifest and SHA, and require the same post-rollout checks.
Record the failed release and rollback result. On first-rollout failure, use
the approved stop-only fallback on the application project. For partial
replacements, reapply the full pair of last known-good image digests.
Stop and escalate to the administrator and database owner if compatibility or
verification fails. Database restore is a distinct decision and procedure.
For the Development commands, see [Development updates by wave](dev-update.md).

## PostgreSQL recovery

Use PostgreSQL 17 client utilities from an administrator-approved execution path
on the appropriate private network. Use a restricted backup identity with the
needed schema and table read access. Provide authentication via restricted
configuration such as a `PGPASSFILE` with mode `0600`. Record separately
the roles, grants, extensions, and server configuration the restore requires.
Do not copy bootstrap passwords into the backup archive.

```bash
# PGHOST, PGDATABASE and PGUSER describe the source via the approved private path.
umask 077
pg_dump --format=custom --file="$backup_dir/database.dump"
pg_restore --list "$backup_dir/database.dump" > "$backup_dir/database.contents"
(cd "$backup_dir" && sha256sum database.dump database.contents > SHA256SUMS)

# Before restoring, switch PGHOST and PGUSER to the approved scratch service.
# scratch_database must be a newly provisioned disposable database.
(cd "$backup_dir" && sha256sum -c SHA256SUMS)
pg_restore --exit-on-error --single-transaction --no-owner --no-privileges \
  --dbname="$scratch_database" "$backup_dir/database.dump"
psql -X -v ON_ERROR_STOP=1 --dbname="$scratch_database" -Atqc 'SELECT 1'
```

In an authorized synthetic exercise, write a marker before dump and assert the
expected value, constraints, and row count after scratch restore. Reapply and
verify approved grants independently with the runtime identity. A successful
`SELECT 1` confirms connectivity only. Logical backups provide the dump's
snapshot, and point-in-time recovery would require separately configured and
tested WAL archiving. Restore to scratch first. Any destination change or
data overwrite requires separate approval.

## Redis and Mailpit

Redis is disposable application cache in this foundation. Rebuild an empty
cache with the correct environment ACL if it is lost, and verify with
synthetic scoped SET/GET/DELETE/TTL operations. Phase 4 uses AOF on its named
volume. If preservation becomes necessary, have the administrator capture a
consistent Redis 7 AOF directory, including its manifest and referenced files,
under the approved service procedure. Avoid copying files during AOF rewrite.
Restore to a disposable Redis instance with the same version and verify
marker values and remaining TTLs before considering a service recovery.
[Redis persistence](https://redis.io/docs/latest/operate/oss_and_stack/management/persistence/)

Mailpit stores bounded synthetic mail. It can restart with an empty store.
If preserving a fixture is required, use a consistent SQLite copy from the
authorized admin procedure and validate it only in an isolated instance.

## Configuration, Git and VPS

1. Keep checksummed copies of the reviewed application and Phase 4 manifests,
   network names, image digests, toolchain versions, and separately protected
   secret sources and recovery access. Restore configuration through the
   administrator, using the correct environment's credentials and least-
   privilege network access.
2. Preserve local Git bundle references with their checksum and recorded
   expected SHA. Check the bundle checksum and use `git bundle verify` from a
   Git repository with any required prerequisite refs. For a full bundle, use
   `git clone /path/to/archive.bundle /path/to/new-scratch-checkout` then check
   `git rev-parse <expected-ref>` and `git fsck --full` in the scratch clone.
   Keep active branches and protected refs outside the exercise.
3. If the VPS is lost, have the administrator establish the approved replacement
   and reinstate original security controls and toolchain pins. Restore the
   private environment topology, least-privilege service identities, secrets,
   and data from independently validated backups. Start and check the pinned
   data services. Redeploy approved application digests and verify the release,
   both environments' isolation, and resource capacity before re-enabling CD.
   Use existing storage and VPS resources under the approved cost boundary.

Capture the recovery point, elapsed time, commands, exact target and checks in
an operator-only incident record. Escalate missing checksums, incomplete or
failed scratch restores, undocumented privileges, or lack of a compatible
release to the administrator and the release or database owner. The local
rollback rehearsal verifies manifest selection. PostgreSQL restore, Redis
persistence, VPS replacement and live application rollback require separately
authorized recovery exercises.

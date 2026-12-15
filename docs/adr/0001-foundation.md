# ADR 0001 — Clean Greenfield foundation

Status: Approved for local implementation by Product Owner.

Start directly from the original README-only `main` in a new local branch. Keep the earlier pilot in an archive and preserve its original evidence. An in-place deletion would retain business commits in the foundation ancestry. The new branch can build and exercise infrastructure through technical probes. Replacing `develop`, running remote automation, and implementing product features each require their applicable approval.

Retain the modular monorepo, Google Cloud VPS and Expo Development Build decisions. Use PostgreSQL as the future source of record, Redis for explicitly owned technical or future cache use, and Mailpit in isolated environments. The neutral smoke exercises dependency wiring without introducing product entities or migrations.

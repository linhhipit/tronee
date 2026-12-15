# Tronee

Greenfield engineering foundation for the Tronee rental marketplace. This branch implements startup, technical health checks and neutral Web and Mobile shells. Business flows and schema are target requirements.

- [Business flow](docs/business-flow.md) and [target schema](docs/database/tronee-mvp-schema.md)
- [Code organization](docs/engineering/code-organization.md), [engineering workflow](docs/engineering/development-workflow.md) and [technology stack](docs/engineering/tech-stack.md)
- [Foundation smoke](docs/runbooks/foundation-smoke.md), [deployment](docs/runbooks/deployment.md) and [recovery](docs/runbooks/recovery.md)

## Local verification

Use .NET SDK 10.0.405 and Node.js 24.24.0. Restore from committed locks. On Bash, run `bash scripts/verify-local.sh` from the checkout with the pinned tools on `PATH`. CI uses the same package scripts. Configure dependencies through variables documented in `.env.example` and the smoke runbook and [API settings](src/Tronee.Api/README.md), then start with `dotnet run --project src/Tronee.Api` and `npm --prefix src/Tronee.Web run dev`. To stop local processes, use Ctrl+C. For Mobile platform setup, see `src/Tronee.Mobile`.

The runtime smoke requires an authorized isolated runner with the correct network and credentials. Browser acceptance requires a separately approved sandboxed executable. CI workflows are prepared for a separately authorized remote rollout.

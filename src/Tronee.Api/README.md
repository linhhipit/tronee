# Tronee API foundation

The API exposes two technical endpoints. The EF Core model is empty and PostgreSQL 17 is the configured SQL target. EF uses the same pooled Npgsql data source as its readiness check. Startup validates settings before listening and delays dependency connections until they are needed.

| Endpoint | Status | Body |
| --- | --- | --- |
| `GET /health/live` | 200 | `{"status":"healthy"}` |
| `GET /health/ready` | 200 | `{"status":"healthy"}` when PostgreSQL `SELECT 1` and Redis `PING` succeed |
| `GET /health/ready` | 503 | `{"status":"unhealthy"}` when either check fails |
| `GET /openapi/v1.json` | 200 | OpenAPI document in Development and Testing |

Health responses are JSON with `Cache-Control: no-store`. Error responses use Problem Details. The response header `X-Trace-Id` matches the `traceId` in Problem Details and the structured request log scope.

## Configuration

Use the environment variables below with the standard ASP.NET Core configuration pipeline. Supply actual credentials through the approved secret store or process environment. Point each environment at its own services and identities.

| Variable | Usage |
| --- | --- |
| `ASPNETCORE_ENVIRONMENT` | `Development` for local work, `Testing` for the test host, or the platform default `Production`. |
| `ASPNETCORE_URLS` | Listener binding. Use an explicit loopback address for a local run. |
| `ConnectionStrings__Postgres` | Required Npgsql connection string. Provide `Host`, `Database` and `Username` explicitly. The default `SSL Mode=VerifyFull` verifies the CA and server name. Provide a CA with `Root Certificate` when needed. Set `SSL Mode=Disable` explicitly for an approved isolated transport without TLS. |
| `ConnectionStrings__Redis` | Required StackExchange.Redis configuration with at least one endpoint. Use the environment-specific ACL user and password. Use `ssl=true` and a certificate-matching name on a TLS listener. Use `ssl=false` explicitly for an approved isolated transport without TLS. |
| `Cors__AllowedOrigins__0` | Optional first exact browser origin, such as `http://localhost:5173`. Increment the index for additional origins. Omission leaves cross-origin access disabled. |
| `Email__Mode` | Leave unset to keep email delivery off, so queued email waits in the outbox. `Smtp` starts the email worker in any environment. Any other value stops startup. |
| `Email__From` | Required with `Email__Mode=Smtp`. One ASCII address without a display name. Recipients see the name Tronee. |
| `Notifications__WebOrigin` | Required with `Email__Mode=Smtp`. HTTPS origin of the Web app, used for links in email. Loopback HTTP is accepted for local work. |
| `Smtp__Host` and `Smtp__Port` | SMTP server. The host is required with `Email__Mode=Smtp`. The default port is `1025`, `587` with `StartTls` and `465` with `ImplicitTls`. |
| `Smtp__Security` | Required with `Email__Mode=Smtp`. `StartTls` requires the upgrade and never continues in clear text. `ImplicitTls` encrypts from the first byte. Both verify the server certificate and its revocation status. Use `None` only for an isolated listener such as Mailpit. |
| `Smtp__Username` and `Smtp__Password` | Optional SMTP credentials. Set both, together with `StartTls` or `ImplicitTls`. |

PostgreSQL uses 2-second connection and command timeouts. Redis has a shared reconnecting multiplexer with a 2-second connect timeout, 1.5-second command timeouts, and fail-fast behavior while disconnected. The readiness service runs both dependency checks concurrently with a 3-second timeout per check. The host allows 15 seconds for shutdown. Use the ingress configuration for HTTPS termination.

Give the API role only its required database access. Provision schema changes with a separate migration identity and review the generated SQL before applying it. Put each transactional operation under one commit owner. Review connection retry policies at the operation boundary and establish idempotence before retrying mutations.

Use an environment-specific Redis ACL and key prefix for cache entries. Give each key an explicit lifetime appropriate to its data. Invalidate or refresh cached values after the authoritative transaction commits and handle cache failures according to each caller's requirements. PostgreSQL remains authoritative for durable data.

## Local run

Use the repository's pinned SDK 10.0.405 and ASP.NET Core runtime 10.0.16. For a backend-only startup check, use two unused loopback ports as synthetic dependency addresses.

```bash
dotnet --list-sdks
dotnet --list-runtimes
dotnet restore src/Tronee.Api/Tronee.Api.csproj --locked-mode
ASPNETCORE_ENVIRONMENT=Development \
ASPNETCORE_URLS=http://127.0.0.1:5080 \
ConnectionStrings__Postgres='Host=127.0.0.1;Port=65432;Database=fixture;Username=fixture;SSL Mode=Disable' \
ConnectionStrings__Redis='127.0.0.1:65379,ssl=false' \
dotnet run --project src/Tronee.Api/Tronee.Api.csproj --no-restore
```

```bash
curl -i http://127.0.0.1:5080/health/live
curl -i http://127.0.0.1:5080/health/ready
curl -fsS http://127.0.0.1:5080/openapi/v1.json
```

The sample is expected to return 200 for liveness and 503 for readiness when those dependency ports are unused.

## Tests

```bash
dotnet restore tests/Tronee.UnitTests/Tronee.UnitTests.csproj --locked-mode
dotnet restore tests/Tronee.IntegrationTests/Tronee.IntegrationTests.csproj --locked-mode
dotnet test tests/Tronee.UnitTests/Tronee.UnitTests.csproj -c Release --no-restore
dotnet test tests/Tronee.IntegrationTests/Tronee.IntegrationTests.csproj -c Release --no-restore
```

The default run uses TestServer and synthetic loopback ports. Run provider fixtures only against approved isolated Testing services.

- Set `TRONEE_RUN_POSTGRES_REDIS_FIXTURES=1`, both application connection strings, and the non-overlapping prefixes `TroneeFixtures__RedisKeyPrefix` and `TroneeFixtures__RedisDeniedKeyPrefix`. The PostgreSQL fixture role needs permission to create a session-local temporary table. The Redis ACL must permit the allowed prefix and deny the other one. The fixture tests authenticated readiness, transaction rollback, Redis access control, deletion and expiration.
- Set `TRONEE_RUN_MAILPIT_FIXTURE=1`, `Smtp__Host`, `Smtp__Port`, and `TroneeFixtures__MailpitApi` for the isolated Mailpit SMTP listener and HTTP origin. The fixture expects the isolated private listener to accept local SMTP without TLS or authentication. The isolation check requires a distinct approved peer HTTP origin in `TroneeFixtures__MailpitPeerApi` so the test can check that the synthetic message is absent there.

The JSON console logs route, status code, duration and trace ID. When diagnosing a 503, check the dependency names emitted by the internal health-check logger, then verify PostgreSQL and Redis using their environment-specific roles. ASP.NET Core exposes the built-in `Microsoft.AspNetCore.Hosting` HTTP metrics. The `Tronee.Api` meter publishes `tronee.health.probe.duration` in seconds, labeled with the dependency and probe status. Collect these meters through an approved local diagnostic process.

#!/usr/bin/env bash
set -euo pipefail
umask 077

: "${1:?Pass an output directory for synthetic migration evidence}"
mkdir -p "$1"
output=$(cd "$1" && pwd)
cd "$(dirname "${BASH_SOURCE[0]}")/../.."
# shellcheck source=scripts/ci/migration-checks.sh
source scripts/ci/migration-checks.sh
export ASPNETCORE_ENVIRONMENT=Testing DOTNET_ENVIRONMENT=Testing DOTNET_CLI_TELEMETRY_OPTOUT=1
unset PGHOST PGHOSTADDR PGPORT PGSERVICE PGOPTIONS PGPASSWORD
export PGSERVICEFILE=/dev/null PGPASSFILE="$output/no-pgpass"
export PGSSLMODE=disable PGGSSENCMODE=disable PGCONNECT_TIMEOUT=8
auth_migration=20261221034246_CreateAuthFoundation
notification_migration=20261221155322_CreateNotifications
property_migration=20261221155522_CreatePropertyFoundation
listing_media_migration=20261221204013_CreateListingMedia
room_publication_migration=20261222000400_SeparateRoomPublicationFlag
admin_mfa_migration=20261223140808_AddAdminMfaAndAudit
kyc_migration=20261223230146_CreateKycTables
add_listing_published_at_migration=20261224103052_AddListingPublishedAt
rental_requests_migration=20261224155608_CreateRentalRequests
chat_migration=20261224163004_CreateChat
amenities_migration=20261225025556_CreateAmenities
favorites_migration=20261225065610_CreateFavoriteListings
contracts_migration=20261225085057_CreateRentalContracts
chat_files_migration=20261225132213_CreateChatMessageAttachments
invoices_migration=20261225170549_CreateInvoices
support_migration=20261225215459_CreateSupportCases
appendices_migration=20261225224613_AddContractAppendices
payments_migration=20261227015548_CreatePayments
instants_migration=20261227055358_PreservePaymentInstants
conflicts_migration=20261227112315_RetainBankTransactionConflicts
return_migration=20261229080321_RecordPhysicalReturn
invitations_migration=20261230010800_AddOccupancyInvitations
early_migration=20261230043000_AddContractEarlyEnds
migration=20261230053700_AddTransferExpiry
expected_history=$(printf '%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s\n%s' "$auth_migration" "$notification_migration" "$property_migration" "$listing_media_migration" "$room_publication_migration" "$admin_mfa_migration" "$kyc_migration" "$add_listing_published_at_migration" "$rental_requests_migration" "$chat_migration" "$amenities_migration" "$favorites_migration" "$contracts_migration" "$chat_files_migration" "$invoices_migration" "$support_migration" "$appendices_migration" "$payments_migration" "$instants_migration" "$conflicts_migration" "$return_migration" "$invitations_migration" "$early_migration" "$migration")
database=tronee_ci_migrations

if [[ -n ${TRONEE_CI_POSTGRES_CONTAINER:-} && -z ${TRONEE_CI_POSTGRES_SOCKET:-} ]]; then
    container=$TRONEE_CI_POSTGRES_CONTAINER
    [[ "$container" =~ ^[0-9a-f]{64}$ ]]
    # The runner reaches the service on its private Docker bridge. No host port is published.
    host=$(docker inspect --format '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' "$container")
    [[ "$host" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]]
    client=(docker exec -i --env PGPASSWORD --env PGAPPNAME "$container" psql -h 127.0.0.1)
    dump=(docker exec -i --env PGPASSWORD "$container" pg_dump -h 127.0.0.1)
    bootstrap=(docker exec -i --user postgres "$container" psql -U postgres)
elif [[ -z ${TRONEE_CI_POSTGRES_CONTAINER:-} && ${TRONEE_CI_POSTGRES_SOCKET:-} == /tmp/tfpg* ]]; then
    # EF-04 rehearsal uses only the socket of a freshly started fixture.
    host=$TRONEE_CI_POSTGRES_SOCKET
    [[ "$host" =~ ^/tmp/tfpg[0-9]+-[a-z0-9_]+$ ]]
    [[ -S "$host/.s.PGSQL.5432" ]]
    client=(psql -h "$host")
    dump=(pg_dump -h "$host")
    bootstrap=("${client[@]}" -U fixture_admin)
else
    printf '%s\n' 'Supply exactly one CI service container or EF-04 fixture socket.' >&2
    exit 1
fi

bootstrap+=(-X -w -v ON_ERROR_STOP=1)
client+=(-X -w -v ON_ERROR_STOP=1 -d "$database")

step() {
    local label=$1
    shift
    printf '\n%s\n' "$label"
    local rc=0
    "$@" || rc=$?
    printf 'exit=%s\n' "$rc"
    return "$rc"
}

printf 'Revision: %s\n' "$(git rev-parse HEAD)"
printf 'Tree: %s\n' "$(git rev-parse HEAD^{tree})"
printf 'Environment: %s\n' "$ASPNETCORE_ENVIRONMENT"

restore=(dotnet restore Tronee.slnx --locked-mode)
if [[ -n ${TRONEE_CI_NUGET_CONFIG:-} ]]; then
    restore+=(--configfile "$TRONEE_CI_NUGET_CONFIG" -p:NuGetAudit=false --disable-parallel)
fi
step 'Restore locked dependencies' "${restore[@]}"
step 'Build migration runner in Release' dotnet build src/Tronee.Api -c Release --no-restore -m:1 -p:UseSharedCompilation=false

migrator_password=$(openssl rand -hex 24)
runtime_password=$(openssl rand -hex 24)

# Keep SQL input and connection credentials out of the evidence. Bootstrap via local peer authentication.
if ! "${bootstrap[@]}" -d postgres > /dev/null 2>&1 <<SQL
SET password_encryption = 'scram-sha-256';
CREATE ROLE tronee_migrator LOGIN PASSWORD '$migrator_password';
CREATE ROLE tronee_runtime LOGIN PASSWORD '$runtime_password';
CREATE DATABASE $database OWNER tronee_migrator;
REVOKE ALL ON DATABASE $database FROM PUBLIC;
GRANT CONNECT ON DATABASE $database TO tronee_runtime;
SQL
then
    printf '%s\n' 'Creating the isolated database and roles failed.' >&2
    exit 1
fi
"${bootstrap[@]}" -d "$database" -c 'ALTER SCHEMA public OWNER TO tronee_migrator; REVOKE ALL ON SCHEMA public FROM PUBLIC;'
verified=$("${bootstrap[@]}" -d postgres -At -c "
    SELECT current_setting('server_version_num')::int / 10000 = 17
        AND (SELECT count(*) = 2 AND bool_and(rolpassword LIKE 'SCRAM-SHA-256$%')
            FROM pg_authid WHERE rolname IN ('tronee_migrator', 'tronee_runtime'));")
test "$verified" = t

migrator_sql() ( export PGPASSWORD=$migrator_password; "${client[@]}" -U tronee_migrator "$@" )
runtime_sql() ( export PGPASSWORD=$runtime_password; "${client[@]}" -U tronee_runtime "$@" )
schema_dump() (
    export PGPASSWORD=$migrator_password
    "${dump[@]}" --schema-only --no-password --restrict-key=TroneeMigrationIntegration17 \
        -U tronee_migrator -d "$database" > "$1"
)

postgres="Host=$host;Port=5432;SSL Mode=Disable;GSS Encryption Mode=Disable"
app=src/Tronee.Api/bin/Release/net10.0/Tronee.Api.dll
migrate() (
    export ConnectionStrings__Postgres="$postgres;Database=${1:-$database};Username=tronee_migrator;Password=$migrator_password"
    dotnet "$app" --migrate-database
)

history() {
    migrator_sql -At -c 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId"'
}

printf 'PostgreSQL %s; separate SCRAM migrator and runtime roles.\n' "$(migrator_sql -At -c 'SHOW server_version')"
test "$(migrator_sql -At -c "SELECT count(*) FROM pg_tables WHERE schemaname='public'")" = 0
step 'Up from an empty database' migrate
test "$(history)" = "$expected_history"
step 'Dump schema after Up' schema_dump "$output/up-first.sql"

step 'Run the same migration runner again' migrate
test "$(history)" = "$expected_history"
step 'Dump schema after the second run' schema_dump "$output/up-again.sql"
step 'Compare Up and second Up byte for byte' cmp "$output/up-first.sql" "$output/up-again.sql"

generate_down() (
    export ConnectionStrings__Postgres="$postgres;Database=$database;Username=tronee_migrator;Password=$migrator_password"
    export ConnectionStrings__Redis='!/tmp/tronee-ci-unused-redis.sock' Smtp__Host='mailpit-testing'
    dotnet ef migrations script "$migration" 0 --project src/Tronee.Api --configuration Release \
        --no-build --output "$output/down.sql"
)
step 'Generate EF Down SQL to migration 0' generate_down
step 'Apply EF Down SQL' migrator_sql < "$output/down.sql"
test "$(migrator_sql -At -c "SELECT tablename FROM pg_tables WHERE schemaname='public'")" = __EFMigrationsHistory
after_down=$(history)
test -z "$after_down"
step 'Up after Down' migrate
test "$(history)" = "$expected_history"
step 'Dump schema after Down and Up' schema_dump "$output/up-after-down.sql"
step 'Compare original Up and Up after Down byte for byte' cmp "$output/up-first.sql" "$output/up-after-down.sql"
sha256sum "$output/up-first.sql" "$output/up-again.sql" "$output/up-after-down.sql"

migration_catalog_sql | step 'Assert migration catalog and list live objects' migrator_sql > "$output/catalog.log"
# The DEV update tool reads the GRANT statements below, so keep comments out of them.
# Contracts are read-only until a deposit can be held and a signing provider is chosen.
# A landlord can already draft an appendix. A table constraint keeps it a draft until signing exists.
grant_runtime_tables() {
    migrator_sql -d "$1" <<'SQL'
GRANT USAGE ON SCHEMA public TO tronee_runtime;
GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE
    "AdminMfaEnrollments", "AdminPermissionGrants", "AuthSessions", "AuthUsers",
    "ExternalLogins", "Notifications", "OutboxMessages", "RefreshCredentials" TO tronee_runtime;
GRANT SELECT, INSERT ON TABLE "AdminAuditEvents", "RentalPropertyReviewDecisions" TO tronee_runtime;
GRANT SELECT, INSERT, UPDATE ON TABLE "KycSessions", "UserIdentities" TO tronee_runtime;
GRANT SELECT, INSERT ON TABLE "IdentityDocumentClaims" TO tronee_runtime;
GRANT SELECT, INSERT, UPDATE ON TABLE "RentalDeposits", "RentalRequests" TO tronee_runtime;
GRANT SELECT, INSERT ON TABLE "ChatMessageAttachments", "ChatMessages", "Conversations" TO tronee_runtime;
GRANT SELECT, INSERT, UPDATE ON TABLE "ConversationParticipants" TO tronee_runtime;
GRANT SELECT, INSERT, UPDATE ON TABLE "Amenities" TO tronee_runtime;
GRANT SELECT, INSERT, DELETE ON TABLE "RentalPropertyAmenities", "RoomAmenities" TO tronee_runtime;
GRANT SELECT, INSERT, DELETE ON TABLE "FavoriteListings" TO tronee_runtime;
GRANT SELECT ON TABLE "BankAccounts", "BankAccountConnections" TO tronee_runtime;
GRANT SELECT, INSERT ON TABLE "PaymentRequests", "BankTransactions" TO tronee_runtime;
GRANT SELECT, INSERT ON TABLE "BankTransactionConflicts" TO tronee_runtime;
GRANT SELECT, INSERT, UPDATE ON TABLE "Invoices" TO tronee_runtime;
GRANT SELECT, INSERT ON TABLE "InvoiceItems", "InvoiceRevisions" TO tronee_runtime;
GRANT SELECT, INSERT, UPDATE ON TABLE "SupportCases" TO tronee_runtime;
GRANT SELECT, INSERT ON TABLE "SupportCaseStatusHistory" TO tronee_runtime;
GRANT SELECT ON TABLE
    "ContractFiles", "ContractSignatures", "ContractSigningSessions", "RentalContracts" TO tronee_runtime;
GRANT SELECT, INSERT, UPDATE ON TABLE "ContractAppendices" TO tronee_runtime;
GRANT SELECT ON TABLE "ContractEarlyEnds" TO tronee_runtime;
GRANT SELECT, INSERT ON TABLE "ContractOccupancyInvitations", "ContractOccupants" TO tronee_runtime;
GRANT SELECT, INSERT ON TABLE "ContractAppendixChanges" TO tronee_runtime;
GRANT SELECT ON TABLE
    "AdministrativeProvinces", "AdministrativeWards", "BillingServiceTypes",
    "ContractTemplates", "RentalPropertyTypes" TO tronee_runtime;
GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE
    "ListingMedia", "RentalProperties", "RentalPropertyApplications", "RentalPropertyEvidence",
    "RentalPropertyLegalDocuments", "RentalPropertyPolicies",
    "RentalPropertyServicePricePublications", "RentalPropertyServicePrices", "RoomPriceTiers", "Rooms" TO tronee_runtime;
SQL
}
grant_runtime_tables "$database"

payment_down() (
    export migrator_password runtime_password
    python3 -B scripts/ci/payment-down.py
)
step 'Verify payment Down guards against concurrent inserts' payment_down

migration_runtime_sql | step 'Check runtime DML and DDL rejection' runtime_sql > "$output/runtime-role.log" 2>&1
migration_constraints_sql | step 'Check Admin grant and outbox constraints' migrator_sql > "$output/constraints.log" 2>&1

race() (
    export PGPASSWORD=$migrator_password
    python3 -B scripts/ci/migration-grant-race.py "${client[@]}" -U tronee_migrator
)
step 'Race two transactions inserting the same active grant' race > "$output/grant-race.log" 2>&1

identity_database=tronee_ci_identity
"${bootstrap[@]}" -d postgres <<SQL
CREATE DATABASE $identity_database OWNER tronee_migrator;
REVOKE ALL ON DATABASE $identity_database FROM PUBLIC;
GRANT CONNECT, CREATE ON DATABASE $identity_database TO tronee_runtime;
SQL
# The opt-in fixture owns its temporary schemas. The migrated public schema stays owned by the migrator.
"${bootstrap[@]}" -d "$identity_database" -c 'ALTER SCHEMA public OWNER TO tronee_migrator; REVOKE ALL ON SCHEMA public FROM PUBLIC;'
step 'Migrate the isolated Identity test database' migrate "$identity_database"
grant_runtime_tables "$identity_database"

run_postgres_tests() (
    local test_results rc=0
    local payments='FullyQualifiedName~Tronee.IntegrationTests.Payments.PaymentPostgresTests'
    local invoices='FullyQualifiedName~Tronee.IntegrationTests.Billing.InvoicePostgresTests'
    local contracts='FullyQualifiedName~Tronee.IntegrationTests.Contracts.ContractPostgresTests'
    local identity='FullyQualifiedName~Tronee.IntegrationTests.Identity.AuthPostgres'
    local chat='FullyQualifiedName~Tronee.IntegrationTests.Communication.ChatPostgresTests'
    local kyc='FullyQualifiedName~Tronee.IntegrationTests.Kyc.KycPostgresTests'
    local notifications='FullyQualifiedName~Tronee.IntegrationTests.Communication.NotificationsPostgresTests'
    local property='FullyQualifiedName~Tronee.IntegrationTests.Properties.PropertyPostgresTests'
    local rentals='FullyQualifiedName~Tronee.IntegrationTests.Rentals.RentalPostgresTests'
    local sample_checkout='FullyQualifiedName~Tronee.IntegrationTests.Rentals.SampleDepositCheckoutTests'
    local sweep='FullyQualifiedName~Tronee.IntegrationTests.Rentals.RentalSweepPageTests'
    local work_items='FullyQualifiedName~Tronee.IntegrationTests.WorkItems.WorkItemPostgresTests'
    test_results=$(mktemp -d "$output/postgres-trx.XXXXXXXX") || return
    trap 'rm -r -- "$test_results"' EXIT
    export TRONEE_RUN_IDENTITY_POSTGRES_FIXTURE=1 TRONEE_RUN_PROPERTY_POSTGRES_FIXTURE=1
    export TroneeFixtures__IdentityPostgres="$postgres;Database=$identity_database;Username=tronee_runtime;Password=$runtime_password"
    dotnet test tests/Tronee.IntegrationTests/Tronee.IntegrationTests.csproj -c Release --no-restore \
        -m:1 -p:UseSharedCompilation=false \
        --filter "$chat|$contracts|$identity|$invoices|$kyc|$notifications|$payments|$property|$rentals|$sample_checkout|$sweep|$work_items" \
        --results-directory "$test_results" --logger 'trx;LogFileName=postgres.trx' \
        --logger 'console;verbosity=normal' || rc=$?
    python3 - "$test_results/postgres.trx" <<'PY' || return
from collections import Counter
import sys
import xml.etree.ElementTree as ET

groups = (
    ("Chat", "Tronee.IntegrationTests.Communication.ChatPostgresTests", 60),
    ("Contracts", "Tronee.IntegrationTests.Contracts.ContractPostgresTests", 101),
    ("Identity", "Tronee.IntegrationTests.Identity.AuthPostgres", 14),
    ("Invoices", "Tronee.IntegrationTests.Billing.InvoicePostgresTests", 93),
    ("Kyc", "Tronee.IntegrationTests.Kyc.KycPostgresTests", 14),
    ("Notifications", "Tronee.IntegrationTests.Communication.NotificationsPostgresTests", 5),
    ("Payments", "Tronee.IntegrationTests.Payments.PaymentPostgresTests", 142),
    ("Property", "Tronee.IntegrationTests.Properties.PropertyPostgresTests", 92),
    ("Rentals", "Tronee.IntegrationTests.Rentals.RentalPostgresTests", 21),
    ("Sample checkout", "Tronee.IntegrationTests.Rentals.SampleDepositCheckoutTests", 21),
    ("Rental sweep", "Tronee.IntegrationTests.Rentals.RentalSweepPageTests", 3),
    ("Work items", "Tronee.IntegrationTests.WorkItems.WorkItemPostgresTests", 19),
)
try:
    root = ET.parse(sys.argv[1]).getroot()
    counters = root.find("./{*}ResultSummary/{*}Counters")
    total, executed, passed, skipped, failed = (
        int(counters.attrib[name]) for name in ("total", "executed", "passed", "notExecuted", "failed")
    )
    classes = {
        definition.attrib["id"]: definition.find("./{*}TestMethod").attrib["className"]
        for definition in root.findall("./{*}TestDefinitions/{*}UnitTest")
    }
    results = root.findall("./{*}Results/{*}UnitTestResult")
    counts = Counter()
    for result in results:
        class_name = classes[result.attrib["testId"]]
        group = next(name for name, prefix, _ in groups if class_name.startswith(prefix))
        if result.attrib["outcome"] != "Passed":
            sys.exit(f"{group} PostgreSQL tests must all pass.")
        counts[group] += 1
except (OSError, ET.ParseError, AttributeError, KeyError, ValueError, StopIteration):
    sys.exit("Missing or invalid TRX evidence for the PostgreSQL integration tests.")

print(f"PostgreSQL totals: total={total} executed={executed} passed={passed} skipped={skipped} failed={failed}")
if not (total == executed == passed == len(results) and skipped == failed == 0):
    sys.exit("PostgreSQL tests must run, all pass and have zero skips.")
for group, _, minimum in groups:
    print(f"{group} PostgreSQL: passed={counts[group]} minimum={minimum}")
    if counts[group] < minimum:
        sys.exit(f"{group} PostgreSQL suite ran fewer than {minimum} cases.")
PY
    return "$rc"
)

# Preserve the console and verified TRX counts, without retaining raw TRX or credentials.
step 'Run Chat, Contracts, Identity, Invoice, Notifications, Payments, Property, Rental and Work item PostgreSQL integration tests' run_postgres_tests 2>&1 |
    while IFS= read -r line || [[ -n $line ]]; do
        line=${line//"$migrator_password"/[REDACTED]}
        printf '%s\n' "${line//"$runtime_password"/[REDACTED]}"
    done | tee "$output/identity-postgres.log"

printf '\nNOT RUN: TRONEE_RUN_POSTGRES_REDIS_FIXTURES requires a Redis service, absent in this job.\n'
printf 'PASS: PostgreSQL 17 migration integration.\n'

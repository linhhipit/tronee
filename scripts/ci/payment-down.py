"""Exercise adjacent EF downgrades only on fresh copies of the empty CI database."""
import os
from pathlib import Path
import re
import secrets
import select
import subprocess
import sys
import tempfile
import time

CLIENT_ENV = {"PATH": os.environ["PATH"], "PGPASSFILE": "/dev/null", "PGCONNECT_TIMEOUT": "5"}
PAYMENTS = "20261227015548_CreatePayments"
INSTANTS = "20261227055358_PreservePaymentInstants"
CONFLICTS = "20261227112315_RetainBankTransactionConflicts"
RETURN = "20261229080321_RecordPhysicalReturn"
INVITATIONS = "20261230010800_AddOccupancyInvitations"
EARLY_ENDS = "20261230043000_AddContractEarlyEnds"
EXPIRY = "20261230053700_AddTransferExpiry"
APPENDIX_TABLE = "ContractAppendices"
EXPIRY_ERROR = "Cannot downgrade while expired appendices exist."
EARLY_TABLE = "ContractEarlyEnds"
EARLY_ERROR = "Cannot downgrade while early end agreements exist."
INVITE_TABLE = "ContractOccupancyInvitations"
INVITE_ERROR = "Cannot downgrade while occupancy invitations exist."
RENTAL = '''INSERT INTO "AuthUsers" ("Id","Email","NormalizedEmail","DisplayName","CreatedAt")
VALUES (md5('u')::uuid,'a@example.invalid','A@EXAMPLE.INVALID','Fixture',now()),(md5('t')::uuid,'t@example.invalid','T@EXAMPLE.INVALID','Fixture',now());
INSERT INTO "AdministrativeProvinces" VALUES ('x','Fixture',true);
INSERT INTO "AdministrativeWards" VALUES ('x','x','Fixture',true);
INSERT INTO "RentalPropertyTypes" VALUES ('x','Fixture','WholeProperty',true);
INSERT INTO "RentalProperties" ("Id","OwnerUserId","PropertyTypeCode","Name","Description","AddressLine","WardCode","Latitude","Longitude","CreatedAt","UpdatedAt")
VALUES(md5('p')::uuid,md5('u')::uuid,'x','Fixture','Fixture','Fixture','x',0,0,now(),now());
INSERT INTO "RentalRequests" ("Id","RentalPropertyId","ApplicantUserId","DesiredStartDate","ExpectedEndDate","ExpectedOccupantCount","MonthlyRentSnapshot","DepositAmountSnapshot","PaymentDaySnapshot","Status","CreatedAt","UpdatedAt")
VALUES(md5('r')::uuid,md5('p')::uuid,md5('t')::uuid,'2027-01-01','2028-01-01',1,100,100,5,'Accepted',now(),now());
'''
INVITE_SEED = RENTAL + '''INSERT INTO "AuthUsers" ("Id","Email","NormalizedEmail","DisplayName","CreatedAt")
    VALUES (md5('guest')::uuid,'g@example.invalid','G@EXAMPLE.INVALID','Guest',now());
INSERT INTO "RentalContracts"
    ("RentalRequestId","PrimaryTenantUserId","StartDate","EndDate","MonthlyRent","PaymentDay",
     "OccupantCount","Status","SigningDeadlineAt","DocumentIssueEscalated","CreatedAt","UpdatedAt")
    VALUES (md5('r')::uuid,md5('t')::uuid,'2027-01-01','2028-01-01',100,5,2,'Active',
            '2026-12-31 00:00Z',false,'2026-12-30 00:00Z','2027-01-01 00:00Z');'''
APPENDIX = '''INSERT INTO "ContractAppendices"
    ("Id","RentalContractId","CreatedByUserId","TenantUserId","EffectiveDate","Status","CreatedAt")
    VALUES (md5('appendix')::uuid,md5('r')::uuid,md5('u')::uuid,md5('t')::uuid,
            '2027-02-01','{status}','2027-01-02 00:00Z');'''
EARLY_END = '''INSERT INTO "ContractEarlyEnds"
    ("RentalContractId","ProposalId","ProposedBy","ProposedAt","ProposedAtTicks","EndDate",
     "PaymentPlan","DepositPlan","AppliedCount","OriginalStartDate","OriginalEndDate",
     "OriginalMonthlyRent","OriginalPaymentDay","OriginalOccupantCount","Tenant","Landlord")
    VALUES (md5('r')::uuid,md5('proposal')::uuid,md5('t')::uuid,'2027-01-02 00:00Z',9,'2027-03-15',
            'Pay the final invoice','Settle after handover',0,'2027-01-01','2028-01-01',
            100,5,2,md5('t')::uuid,md5('u')::uuid);'''
INVITE = '''INSERT INTO "ContractOccupancyInvitations"
    ("Id","RentalContractId","IssuerId","UserId","MoveInDate","CreatedAt")
    VALUES (md5('invite')::uuid,md5('r')::uuid,md5('t')::uuid,md5('guest')::uuid,
            '2027-02-01','2027-01-02 00:00Z');'''
RETURN_SEED = RENTAL + '''INSERT INTO "RentalContracts"
    ("RentalRequestId","PrimaryTenantUserId","StartDate","EndDate","MonthlyRent","PaymentDay",
     "OccupantCount","Status","SigningDeadlineAt","DocumentIssueEscalated","CreatedAt","UpdatedAt",
     "ReturnedAt","ReturnEvidenceReference")
    VALUES (md5('r')::uuid,md5('t')::uuid,'2027-01-01','2028-01-01',100,5,1,'AwaitingHandover',
            '2026-12-31 00:00Z',false,'2026-12-30 00:00Z','2028-01-01 00:00Z',
            '2028-01-01 00:00Z','fixture-return');'''
SEED = RENTAL + '''INSERT INTO "RentalDeposits" VALUES(md5('r')::uuid,now()+interval '1 day','PendingPayment',now(),now());
INSERT INTO "BankAccounts" ("Id","BankBin","AccountNumberEncrypted","AccountHolderName") VALUES(md5('a')::uuid,'fixture','fixture','fixture');
INSERT INTO "BankAccountConnections" ("Id","BankAccountId","Provider","ExternalConnectionId","Status") VALUES(md5('c')::uuid,md5('a')::uuid,'fixture','first','Active');
'''
REQUEST = '''INSERT INTO "PaymentRequests"
    ("Id","RentalDepositId","ConnectionId","ReferenceCode","Amount","CreatedAt","CreatedAtTickRemainder")
    VALUES (md5('q')::uuid,md5('r')::uuid,md5('c')::uuid,'ref',100,'2026-01-01 00:00:00Z',{created});'''
BANK = '''INSERT INTO "BankTransactions"
    ("Id","ConnectionId","ExternalTransactionId","Direction","Amount","Currency","Review",
     "OccurredAt","ObservedAt","OccurredAtTickRemainder","ObservedAtTickRemainder")
    VALUES (md5('b')::uuid,md5('c')::uuid,'external','Incoming',100,'VND','Unmatched',
            '2026-01-01 00:00:00Z','2026-01-02 00:00:00Z',{occurred},{observed});'''
CONFLICT = '''INSERT INTO "BankTransactionConflicts"
    ("Id","BankTransactionId","PaymentRequestId","Amount","Currency","Direction",
     "OccurredAt","ObservedAt","OccurredAtTickRemainder","ObservedAtTickRemainder")
    VALUES (md5('variant')::uuid,md5('b')::uuid,md5('q')::uuid,99,'VND','Incoming',
            '2026-01-01 00:00:00Z','2026-01-02 00:00:00Z',0,9);'''
LIMITS = "SET statement_timeout='15s'; SET idle_in_transaction_session_timeout='25s';\n"
HISTORY = '''SELECT "MigrationId", "ProductVersion" FROM "__EFMigrationsHistory" ORDER BY 1;'''
COLUMNS = """SELECT table_name, column_name FROM information_schema.columns WHERE table_schema='public';"""
RETURN_COLUMNS = {"RentalContracts|ReturnedAt", "RentalContracts|ReturnEvidenceReference"}
ACL = """SELECT relname, relowner, relacl FROM pg_class WHERE relnamespace='public'::regnamespace
         ORDER BY relname;"""
TICKS = """SELECT count(*) FROM information_schema.columns WHERE table_schema='public'
           AND table_name IN ('PaymentRequests','BankTransactions') AND column_name LIKE '%TickRemainder';"""


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def clients():
    socket = os.getenv("TRONEE_CI_POSTGRES_SOCKET", "")
    container = os.getenv("TRONEE_CI_POSTGRES_CONTAINER", "")
    if not socket and re.fullmatch("[0-9a-f]{64}", container):
        docker = ["docker", "exec", "-i"]
        return (docker + ["--user", "postgres", container, "psql", "-U", "postgres"],
                docker + ["--env", "PGPASSWORD", container, "psql", "-h", "127.0.0.1"])
    if (not container and re.fullmatch("/tmp/tfpg[0-9]+-[a-z0-9_]+", socket)
            and Path(socket, ".s.PGSQL.5432").is_socket()):
        client = ["psql", "-h", socket]
        return client + ["-U", "fixture_admin"], client
    raise RuntimeError("Expected one isolated CI PostgreSQL fixture")


def generate(start, end):
    with tempfile.TemporaryDirectory() as folder:
        path = Path(folder, "down.sql")
        # EF generates SQL offline. Do not inherit a caller's connection string or CI passwords.
        env = {k: v for k, v in os.environ.items() if k not in ("migrator_password", "runtime_password")}
        env.update(ConnectionStrings__Postgres=f"Host={folder};Database=tronee_test;Username=tronee_migrator",
                   ConnectionStrings__Redis="!/tmp/tronee-ci-unused-redis.sock", Smtp__Host="mailpit-testing")
        subprocess.run(["dotnet", "ef", "migrations", "script", start, end, "--project",
                        "src/Tronee.Api", "--configuration", "Release", "--no-build",
                        "--output", path], env=env, check=True, timeout=90, capture_output=True)
        return path.read_text(encoding="utf-8-sig")


class Fixture:
    def __init__(self, expiry_down, early_down=None, invite_down=None, return_down=None):
        admin, client = clients()
        self.name = "tronee_ci_down_" + secrets.token_hex(8)
        self.client = client + ["-d", self.name]
        self.options = ["-XqAtw", "-v", "ON_ERROR_STOP=1", "-v", "VERBOSITY=verbose"]
        # Never attach to a pre-existing target. The CI service owns teardown.
        subprocess.run(admin + self.options + ["-d", "postgres"], check=True, timeout=30, env=CLIENT_ENV,
                       input=LIMITS + f"CREATE DATABASE {self.name} TEMPLATE tronee_ci_migrations "
                       "OWNER tronee_migrator;", text=True, capture_output=True)
        require(self.query("SELECT current_database(), current_setting('server_version_num')::int / 10000")
                == self.name + "|17", "Unexpected database or PostgreSQL version")
        require(self.query('''SELECT NOT EXISTS (SELECT FROM "RentalContracts")
            AND NOT EXISTS (SELECT FROM "ContractAppendices")
            AND NOT EXISTS (SELECT FROM "ContractEarlyEnds")
            AND NOT EXISTS (SELECT FROM "ContractOccupancyInvitations")
            AND NOT EXISTS (SELECT FROM "BankTransactions")
            AND NOT EXISTS (SELECT FROM "PaymentRequests")
            AND NOT EXISTS (SELECT FROM "BankTransactionConflicts");''') == "t", "Expected empty tables")
        if expiry_down is not None:
            self.empty_down(expiry_down, EXPIRY, EARLY_ENDS, 3)
        if early_down is not None:
            self.empty_down(early_down, EARLY_ENDS, INVITATIONS, 3)
        if invite_down is not None:
            self.empty_down(invite_down, INVITATIONS, RETURN, 3)
        if return_down is not None:
            self.empty_down(return_down, RETURN, CONFLICTS, 3)

    def command(self, role):
        return dict(args=self.client + self.options + ["-U", "tronee_" + role],
                    env=dict(CLIENT_ENV, PGPASSWORD=os.environ[role + "_password"]),
                    stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)

    def query(self, sql, role="migrator"):
        return subprocess.run(**self.command(role), input=LIMITS + sql, check=True,
                              timeout=20).stdout.strip()

    def empty_down(self, sql, start, end, ticks):
        before = self.query(HISTORY).splitlines()
        require([row.split("|")[0] for row in before[-2:]] == [end, start], "Unexpected history")
        if start in (EXPIRY, EARLY_ENDS, INVITATIONS, RETURN):
            columns = set(self.query(COLUMNS).splitlines())
            require(RETURN_COLUMNS <= columns, "Missing physical return columns before Down")
        if start == EXPIRY:
            signing = '''SELECT pg_get_constraintdef(oid) FROM pg_constraint
                         WHERE conrelid='public."ContractAppendices"'::regclass
                           AND conname='CK_ContractAppendices_SigningClosed' AND convalidated;'''
            closed = self.query(signing)
            require(closed, "Missing signing guard before expiry Down")
            appendix_acl = '''SELECT relowner, relacl FROM pg_class
                              WHERE oid='public."ContractAppendices"'::regclass;'''
            acl = self.query(appendix_acl)
        self.query(sql)
        require(self.query(HISTORY).splitlines() == before[:-1], "Wrong history after Down")
        if start == EXPIRY:
            require(self.query(appendix_acl) == acl, "Appendix owner or ACL changed after expiry Down")
            require(self.query(signing) == closed and set(self.query(COLUMNS).splitlines()) == columns,
                    "Signing guard or columns changed after expiry Down")
            status = self.query('''SELECT pg_get_constraintdef(oid) FROM pg_constraint
                WHERE conrelid='public."ContractAppendices"'::regclass
                  AND conname='CK_ContractAppendices_Status' AND convalidated;''')
            require(set(re.findall(r"'([^']+)'", status)) == {
                "Draft", "PendingSignatures", "AwaitingDocument", "Signed", "Applied",
                "Cancelled", "Withdrawn", "Declined", "Conflict"
            }, "Expected legacy appendix status constraint after expiry Down")
        if start == EARLY_ENDS:
            require(self.query('''SELECT to_regclass('public."ContractEarlyEnds"') IS NULL;''')
                    == "t", "Early end table remains after Down")
            require(set(self.query(COLUMNS).splitlines()) ==
                    {c for c in columns if not c.startswith(EARLY_TABLE + "|")},
                    "Unexpected column changes after early end Down")
        if start == INVITATIONS:
            require(self.query("""SELECT to_regclass('public."ContractOccupancyInvitations"') IS NULL;""")
                    == "t", "Invitation table remains after Down")
            require(set(self.query(COLUMNS).splitlines()) ==
                    {c for c in columns if not c.startswith(INVITE_TABLE + "|")},
                    "Unexpected column changes after invitation Down")
        if start == RETURN:
            require(set(self.query(COLUMNS).splitlines()) == columns - RETURN_COLUMNS,
                    "Unexpected column changes after physical return Down")
        conflicts_missing = self.query("""SELECT to_regclass('public."BankTransactionConflicts"') IS NULL;""")
        require(conflicts_missing == ("f" if end in (EARLY_ENDS, INVITATIONS, RETURN, CONFLICTS) else "t")
                and self.query(TICKS) == str(ticks), "Unexpected objects after Down")
        print(f"PASS empty Down {start} -> {end}", flush=True)

    def legacy_occupant_down(self, expiry_down, early_down, sql):
        occupant = '''INSERT INTO "ContractOccupants"
            ("Id","RentalContractId","UserId","MoveInDate","MoveOutDate","CreatedAt")
            VALUES (md5('legacy')::uuid,md5('r')::uuid,md5('guest')::uuid,
                    '2027-02-01','2027-03-01','2027-01-02 00:00Z');'''
        self.query("BEGIN; " + INVITE_SEED + occupant + APPENDIX.format(status="Draft") + " COMMIT;", "migrator")
        require(self.query('SELECT count(*) FROM "ContractOccupancyInvitations";', "runtime") == "0",
                "Unexpected invitation for legacy occupant")
        evidence = '''SELECT to_jsonb(o), to_jsonb(c) FROM "ContractOccupants" o
                      JOIN "RentalContracts" c ON c."RentalRequestId" = o."RentalContractId";'''
        expected = self.query(evidence, "runtime")
        require(len(expected.splitlines()) == 1, "Expected one legacy occupant and contract")
        appendix = '''SELECT to_jsonb(a) FROM "ContractAppendices" a;'''
        draft = self.query(appendix, "runtime")
        require(draft, "Missing legacy appendix")
        self.empty_down(expiry_down, EXPIRY, EARLY_ENDS, 3)
        require(self.query(appendix, "runtime") == draft and self.query(evidence, "runtime") == expected,
                "Legacy appendix, occupant or contract changed after expiry Down")
        self.empty_down(early_down, EARLY_ENDS, INVITATIONS, 3)
        require(self.query(appendix, "runtime") == draft, "Legacy appendix changed after early end Down")
        require(self.query(evidence, "runtime") == expected, "Legacy data changed after early end Down")
        self.empty_down(sql, INVITATIONS, RETURN, 3)
        require(self.query(appendix, "runtime") == draft, "Legacy appendix changed after invitation Down")
        require(self.query(evidence, "runtime") == expected, "Legacy occupant or contract changed")
        print("PASS invitation Down preserves legacy occupant and contract", flush=True)

    def runtime_occupant(self):
        # Use the invitation committed by the race only after both Down checks.
        self.query("""INSERT INTO "ContractOccupants"
            ("Id","RentalContractId","UserId","MoveInDate","MoveOutDate","CreatedAt")
            SELECT "Id","RentalContractId","UserId","MoveInDate",NULL,'2027-01-02 00:01Z'
            FROM "ContractOccupancyInvitations"
            WHERE "Id" = md5('invite')::uuid AND "UserId" = md5('guest')::uuid;""", "runtime")
        require(self.query("""SELECT count(*) FROM "ContractOccupants" o
            JOIN "ContractOccupancyInvitations" i USING ("Id","RentalContractId","UserId","MoveInDate")
            JOIN "RentalContracts" c ON c."RentalRequestId" = o."RentalContractId"
            WHERE o."Id" = md5('invite')::uuid AND o."MoveOutDate" IS NULL
              AND o."CreatedAt" = '2027-01-02 00:01Z' AND c."PrimaryTenantUserId" = i."IssuerId";""",
                           "runtime") == "1", "Missing runtime occupant matching the invitation and contract")
        print("PASS runtime inserts and reads an occupant matching the invitation", flush=True)

    def blocked_return_down(self, sql):
        history, acl = self.query(HISTORY), self.query(ACL)
        require([row.split("|")[0] for row in history.splitlines()[-2:]] == [CONFLICTS, RETURN],
                "Unexpected physical return history")
        # Runtime can only read contracts. Commit the fixture before attempting Down.
        self.query("BEGIN; " + RETURN_SEED + " COMMIT;", "migrator")
        evidence = '''SELECT to_jsonb(c) FROM "RentalContracts" c
                      WHERE "ReturnedAt" = '2028-01-01 00:00Z'
                        AND "ReturnEvidenceReference" = 'fixture-return';'''
        expected = self.query(evidence, "runtime")
        require(expected, "Missing physical return evidence")
        down = subprocess.run(**self.command("migrator"), input=LIMITS + sql, timeout=20)
        require(down.returncode == 3 and re.search(
            r"^ERROR:\s+P0001:\s+Cannot downgrade while physical return evidence exists\.$",
            down.stderr, re.M), f"Unexpected physical return Down result, exit={down.returncode}")
        require(self.query(evidence, "runtime") == expected, "Physical return evidence changed")
        require(self.query(HISTORY) == history and self.query(ACL) == acl, "History or ACL changed")
        print("PASS physical return Down blocked with evidence", flush=True)

    def race(self, table, insert, sql, message):
        history, acl = self.query(HISTORY), self.query(ACL)
        tables = ["PaymentRequests", "BankTransactions"]
        writer_role = "migrator" if table in (APPENDIX_TABLE, EARLY_TABLE) else "runtime"
        if table in (APPENDIX_TABLE, EARLY_TABLE, INVITE_TABLE):
            tables = [table]
        elif table == "BankTransactionConflicts":
            tables.append(table)
        order = '"RentalContractId", "ProposalId"' if table == EARLY_TABLE else '"Id"'
        evidence = "".join(f'SELECT jsonb_agg(to_jsonb(t) ORDER BY {order}) FROM "{name}" t;\n'
                           for name in tables)
        grants = {name: "INSERT,SELECT" for name in tables}
        if table == APPENDIX_TABLE:
            require([row.split("|")[0] for row in history.splitlines()[-2:]] == [EARLY_ENDS, EXPIRY],
                    "Unexpected expiry history")
            grants[table] = "INSERT,SELECT,UPDATE"
        if table == EARLY_TABLE:
            require([row.split("|")[0] for row in history.splitlines()[-2:]] == [INVITATIONS, EARLY_ENDS],
                    "Unexpected early end history")
            grants[table] = "SELECT"
        if table == INVITE_TABLE:
            grants["ContractOccupants"] = "INSERT,SELECT"
        for name, privileges in grants.items():
            require(self.query(f"""SELECT string_agg(privilege_type, ',' ORDER BY privilege_type)
                FROM information_schema.table_privileges WHERE table_schema='public'
                AND table_name='{name}' AND grantee='tronee_runtime';""") == privileges,
                    f"Unexpected runtime grants on {name}")
        if table == EARLY_TABLE:
            denied = subprocess.run(**self.command("runtime"), input=LIMITS + "BEGIN; " + insert + "ROLLBACK;",
                                    timeout=20)
            require(denied.returncode == 3 and re.search(r"^ERROR:\s+42501:", denied.stderr, re.M),
                    "Expected runtime INSERT denial on early end agreements")
        expected = self.query("BEGIN; " + insert + evidence + "ROLLBACK;", writer_role)
        require(expected, "Missing evidence in the rollback control")
        with subprocess.Popen(**self.command(writer_role), stdin=subprocess.PIPE) as writer, \
                subprocess.Popen(**self.command("migrator"), stdin=subprocess.PIPE) as down:
            try:
                writer.stdin.write(LIMITS + "BEGIN; " + insert + "SELECT pg_backend_pid();\n")
                writer.stdin.flush()
                require(select.select([writer.stdout], [], [], 8)[0], "Writer timeout")
                pid = int(writer.stdout.readline())
                down.stdin.write(LIMITS + sql + "\n")
                down.stdin.flush()
                deadline = time.monotonic() + 8
                while time.monotonic() < deadline:
                    blocked = self.query(f"""SELECT count(*) FROM pg_locks l
                        JOIN pg_stat_activity a ON a.pid=l.pid AND a.datid=l.database
                        WHERE a.datname=current_database() AND a.usename=current_user
                        AND l.relation='public."{table}"'::regclass AND NOT l.granted
                        AND l.mode='AccessExclusiveLock' AND {pid}=ANY(pg_blocking_pids(l.pid));""")
                    if blocked == "1":
                        break
                    time.sleep(0.05)
                else:
                    raise RuntimeError(f"No AccessExclusiveLock waiting for {writer_role} writer")
                writer.communicate("COMMIT;\n", timeout=8)
                require(writer.returncode == 0, "Writer commit failed")
                _, error = down.communicate(timeout=8)
                require(down.returncode == 3 and re.search(
                    r"^ERROR:\s+P0001:\s+" + re.escape(message) + "$", error, re.M),
                    f"Unexpected Down result for {table}, exit={down.returncode}")
            finally:
                for process in (writer, down):
                    if process.poll() is None:
                        process.kill()
                        process.wait(timeout=5)
        require(self.query(evidence, "runtime") == expected, "Committed evidence changed")
        require(self.query(HISTORY) == history and self.query(ACL) == acl, "History or ACL changed")
        if table in (APPENDIX_TABLE, EARLY_TABLE, INVITE_TABLE):
            label = {APPENDIX_TABLE: "expired appendix", EARLY_TABLE: "early end agreement",
                     INVITE_TABLE: "invitation"}[table]
            # Retry with the writer already committed, independent of lock timing.
            retry = subprocess.run(**self.command("migrator"), input=LIMITS + sql, timeout=20)
            require(retry.returncode == 3 and re.search(
                r"^ERROR:\s+P0001:\s+" + re.escape(message) + "$", retry.stderr, re.M),
                f"Unexpected Down result with committed {label}")
            require(self.query(evidence, "runtime") == expected, f"Committed {label} changed")
            require(self.query(HISTORY) == history and self.query(ACL) == acl, "History or ACL changed")
            print(f"PASS {label} Down blocked with committed data", flush=True)
        print(f"PASS {table} pg_blocking_pids COMMIT P0001 {message} evidence/history/ACL", flush=True)


if __name__ == "__main__":
    require(len(sys.argv) == 1, "This CI check takes no arguments")
    clients()
    expiry_down = generate(EXPIRY, EARLY_ENDS)
    early_down = generate(EARLY_ENDS, INVITATIONS)
    invite_down = generate(INVITATIONS, RETURN)
    return_down = generate(RETURN, CONFLICTS)
    conflict_down = generate(CONFLICTS, INSTANTS)
    tick_down = generate(INSTANTS, PAYMENTS)
    # Only this disposable copy may admit Expired rows. Never reuse it for older Downs.
    expired = Fixture(None)
    expired.query(INVITE_SEED + '''ALTER TABLE "ContractAppendices"
        DROP CONSTRAINT "CK_ContractAppendices_SigningClosed";''', "migrator")
    expired.race(APPENDIX_TABLE, APPENDIX.format(status="Expired"), expiry_down, EXPIRY_ERROR)
    early = Fixture(expiry_down)
    early.query(INVITE_SEED)
    early.race(EARLY_TABLE, EARLY_END, early_down, EARLY_ERROR)
    Fixture(None).legacy_occupant_down(expiry_down, early_down, invite_down)
    invitations = Fixture(expiry_down, early_down)
    invitations.query(INVITE_SEED)
    invitations.race(INVITE_TABLE, INVITE, invite_down, INVITE_ERROR)
    invitations.runtime_occupant()
    Fixture(expiry_down, early_down, invite_down).blocked_return_down(return_down)
    empty = Fixture(expiry_down, early_down, invite_down, return_down)
    empty.empty_down(conflict_down, CONFLICTS, INSTANTS, 3)
    empty.empty_down(tick_down, INSTANTS, PAYMENTS, 0)

    conflict = Fixture(expiry_down, early_down, invite_down, return_down)
    conflict.query(SEED + REQUEST.format(created="NULL") + BANK.format(occurred="NULL", observed="NULL"))
    conflict.race("BankTransactionConflicts", CONFLICT, conflict_down,
                  "Cannot downgrade while bank transaction conflict evidence exists.")
    for value in (0, 9):
        for field in ("created", "occurred", "observed"):
            db = Fixture(expiry_down, early_down, invite_down, return_down)
            db.empty_down(conflict_down, CONFLICTS, INSTANTS, 3)
            db.query(SEED)
            ticks = dict(created="NULL", occurred="NULL", observed="NULL")
            ticks[field] = value
            request = field == "created"
            print(f"Testing {field}={value}", flush=True)
            db.race("PaymentRequests" if request else "BankTransactions",
                    (REQUEST if request else BANK).format(**ticks), tick_down,
                    "Cannot downgrade while payment tick remainders exist.")

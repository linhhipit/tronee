"""Confirm two overlapping inserts on the same active Admin grant."""
import os
import subprocess
import sys
import time

psql = sys.argv[1:]
common = os.environ.copy()
statement = '''INSERT INTO "AdminPermissionGrants"
("Id","AdminUserId","Permission","ScopeType","GrantedAt")
VALUES ('20000000-0000-0000-0000-00000000000{}',
        '10000000-0000-0000-0000-000000000001', 'support', 'Global', '2026-12-21T00:00:00Z');'''

def invoke(sql):
    return subprocess.check_output(psql + ["-At", "-c", sql], text=True, timeout=5, env=common).strip()

invoke('''INSERT INTO "AuthUsers" ("Id","Email","NormalizedEmail","DisplayName","Role","CreatedAt")
VALUES ('10000000-0000-0000-0000-000000000001', 'race@example.invalid', 'RACE@EXAMPLE.INVALID',
        'Synthetic race', 'Admin', '2026-12-21T00:00:00Z');''')

def connect(label):
    return subprocess.Popen(
        psql + ["-qAt"], text=True, stdin=subprocess.PIPE,
        stdout=subprocess.PIPE, stderr=subprocess.PIPE, env=common | {"PGAPPNAME": label}
    )

def send(connection, sql):
    connection.stdin.write(sql + "\n")
    connection.stdin.flush()

with connect("identity_c3_grant_a") as first, connect("identity_c3_grant_b") as second:
    try:
        send(first, "BEGIN; " + statement.format(1) + " SELECT 'first_inserted';")
        assert first.stdout.readline().strip() == "first_inserted"
        print("Kết nối A đã insert và giữ transaction mở.", flush=True)
        send(second, "\\set VERBOSITY verbose\n" + statement.format(2))
        deadline = time.monotonic() + 5
        observation = ""
        while time.monotonic() < deadline:
            observation = invoke("""
                SELECT b.wait_event_type || '/' || b.wait_event
                FROM pg_stat_activity b, pg_stat_activity a
                WHERE b.application_name = 'identity_c3_grant_b' AND a.application_name = 'identity_c3_grant_a'
                  AND a.pid = ANY(pg_blocking_pids(b.pid));
            """)
            if observation:
                break
            time.sleep(0.05)
        assert observation == "Lock/transactionid", observation
        print(f"Quan sát pg_blocking_pids: B bị A giữ ở {observation}.", flush=True)
        send(first, "COMMIT;\n\\q")
        first_exit = first.wait(timeout=5)
        second_exit = second.wait(timeout=5)
        error = second.stderr.read()
        print(f"Kết nối A exit={first_exit}, kết nối B exit={second_exit}.")
        print(error, end="")
        assert first_exit == 0 and second_exit == 3
        assert "23505" in error and "IX_AdminPermissionGrants_ActiveScope" in error
    finally:
        for connection in (first, second):
            if connection.poll() is None:
                connection.kill()
                connection.wait(timeout=5)

result = invoke('''SELECT "Id" FROM "AdminPermissionGrants" WHERE "RevokedAt" IS NULL;''')
assert result == "20000000-0000-0000-0000-000000000001", result
print(f"PASS: đúng một grant đang hiệu lực, thuộc kết nối A, id={result}.")
assert invoke('''DELETE FROM "AdminPermissionGrants"; DELETE FROM "AuthUsers";''') == "DELETE 1\nDELETE 1"

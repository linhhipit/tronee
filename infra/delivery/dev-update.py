#!/usr/bin/python3 -B
"""Update the running Development stack one checked phase at a time.

Run as root on tronee-dev from the root-owned checkout of the release.
Follow docs/runbooks/dev-update.md. Every phase takes the shared Development
lock, prints OK or STOP, never prints secrets and never deletes images, volumes
or the live database. A STOP leaves the evidence in place for inspection.
"""

import argparse
import base64
from contextlib import contextmanager
import fcntl
import functools
import getpass
import hashlib
import hmac
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import socket
import subprocess
import sys
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))
import validate_dev_cloudflare as edge  # noqa: E402

ROOT = Path(__file__).resolve().parents[2]
DOCKER, LOCK, CONFIG, RELEASES, BACKUPS = (Path(path) for path in (
    "/usr/bin/docker", "/run/tronee-dev-bootstrap.lock", "/etc/tronee-apps/development",
    "/var/lib/tronee-dev-release", "/var/backups/tronee-dev"))
OWNER = 0
MIN_FREE_BYTES = 10 * 1024 ** 3
DATA_PROJECT, APPS, TUNNEL = "tronee-dev", "tronee-dev-apps", "tronee-dev-tunnel"
DATA_NETWORK, APP_NETWORK = "tronee-dev_private", "tronee-dev-apps_application"
ADMIN, MIGRATOR, RUNTIME = "tronee_bootstrap", "tronee_dev_migrator", "tronee_dev_app"
DATABASE = "tronee"
trusted_ingress_mount = "/run/tronee/dev-ingress/nginx/trusted-ingress"
UNITS, HISTORY = "Features/Property/Catalog/administrative-units.manifest.json", "__EFMigrationsHistory"
PRIVILEGES = ("SELECT", "INSERT", "UPDATE", "DELETE", "TRUNCATE", "REFERENCES", "TRIGGER", "MAINTAIN")
USER_KEYS = {"username", "user name", "user id", "userid", "uid", "user"}
PASSWORD_KEYS = {"password", "pwd", "psw"}


class Stop(Exception):
    pass


def require(condition, message):
    if not condition:
        raise Stop(message)


def say(message):
    print(message, flush=True)


def stamp():
    return time.strftime("%Y%m%dT%H%M%SZ", time.gmtime())


# Processes and files

def run(command, *, data=None, env=None, timeout=120, label=None):
    label = label or " ".join(map(str, command[:3]))
    try:
        result = subprocess.run(
            [str(part) for part in command], capture_output=True, timeout=timeout,
            **({"stdin": subprocess.DEVNULL} if data is None else {"input": data}),
            env={"PATH": "/usr/bin:/bin:/usr/sbin", "LC_ALL": "C", "HOME": "/root", **(env or {})}, cwd=ROOT)
    except subprocess.TimeoutExpired:
        raise Stop(f"{label}: timed out after {timeout}s") from None
    if result.returncode:
        lines = result.stderr.decode("utf-8", "replace").strip().splitlines()
        causes = [line.strip() for line in lines if re.search(r"exception|error|fatal", line, re.I)] or lines[-1:]
        raise Stop(f"{label}: exit {result.returncode}. {causes[0][:300] if causes else ''}")
    return result.stdout


def docker(*args, **options):
    options.setdefault("label", f"docker {args[0]}")
    return run([DOCKER, *args], **options)


def write_private(path, data, *, mode=0o600, group=None):
    """Replace a file atomically. Its content is never readable by other users."""
    path = Path(path)
    temporary = path.with_name(f".{path.name}.{secrets.token_hex(6)}")
    fd = os.open(temporary, os.O_CREAT | os.O_EXCL | os.O_WRONLY | os.O_NOFOLLOW, 0o600)
    try:
        with os.fdopen(fd, "wb") as file:
            file.write(data)
            file.flush()
            if group is not None:
                os.fchown(file.fileno(), OWNER, group)
            os.fchmod(file.fileno(), mode)
            os.fsync(file.fileno())
        os.replace(temporary, path)
    except BaseException:
        temporary.unlink(missing_ok=True)
        raise
    sync(path.parent)


def sync(directory):
    fd = os.open(directory, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def private_directory(path):
    path.mkdir(mode=0o700, parents=True, exist_ok=True)
    info = path.lstat()
    require(path.is_dir() and not path.is_symlink() and info.st_uid == OWNER and not info.st_mode & 0o077,
            f"{path} must be a private root-owned directory (0700)")


def owned_directory(path, uid, gid, mode):
    """Create or repair a directory that a container user reads. mkdir alone would apply the umask."""
    path.mkdir(mode=0o700, exist_ok=True)
    require(path.is_dir() and not path.is_symlink(), f"{path} must be a directory")
    os.chown(path, uid, gid)
    path.chmod(mode)


def read_env(path):
    require(path.is_file() and not path.is_symlink(), f"Missing {path}")
    info = path.stat()
    require(info.st_uid == OWNER and not info.st_mode & 0o077, f"{path} must be root-owned with mode 0600")
    return edge.parse_raw_env_file(path)


def update_env(path, values):
    """Set keys in place and keep every other line."""
    remaining = dict(values)
    lines = []
    for line in path.read_text(encoding="utf-8").splitlines():
        key = line.split("=", 1)[0].strip()
        if "=" in line and not line.lstrip().startswith("#") and key in values:
            if key in remaining:
                lines.append(f"{key}={remaining.pop(key)}")
        else:
            lines.append(line)
    lines += [f"{key}={value}" for key, value in remaining.items()]
    write_private(path, ("\n".join(lines) + "\n").encode())


def check_disk(minimum=None):
    minimum = MIN_FREE_BYTES if minimum is None else minimum
    free = shutil.disk_usage("/").free
    require(free >= minimum, f"Only {free / 1024 ** 3:.1f} GB free, {minimum / 1024 ** 3:.0f} GB required")
    say(f"Disk: {free / 1024 ** 3:.1f} GB free")


@contextmanager
def locked():
    fd = os.open(LOCK, os.O_CREAT | os.O_NOFOLLOW | os.O_RDWR | os.O_CLOEXEC, 0o600)
    with os.fdopen(fd, "rb") as file:
        try:
            fcntl.flock(file, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise Stop("The Development lock is held by another session") from None
        yield


# Release inputs

def load_release(manifest, revision):
    return json.loads(run([sys.executable, "-B", ROOT / "infra/delivery/release.py", "select", manifest, revision],
                          label="Release manifest"))


def check_checkout(revision):
    head = run(["/usr/bin/git", "-C", ROOT, "rev-parse", "HEAD"], label="Checkout revision").decode().strip()
    require(head == revision, f"This checkout is {head[:12]}, but the release is {revision[:12]}")


def check_images(release):
    for service, image in release["images"].items():
        info = json.loads(docker("image", "inspect", image, label=f"Local {service} image"))[0]
        labels = info["Config"].get("Labels") or {}
        require(image in (info.get("RepoDigests") or [])
                and labels.get("org.opencontainers.image.revision") == release["revision"],
                f"Local {service} image does not match the approved digest and revision")


def container(project, service, *, required=True):
    ids = docker("ps", "-aq", "--no-trunc", "--filter", f"label=com.docker.compose.project={project}",
                 "--filter", f"label=com.docker.compose.service={service}").decode().split()
    require(len(ids) == 1 or (not ids and not required), f"Expected one {project} {service} container, found {len(ids)}")
    return json.loads(docker("inspect", ids[0]))[0] if ids else None


def expected_migrations():
    pattern = re.compile(r"\d{14}_\w+")
    names = {path.stem for path in (ROOT / "src/Tronee.Api/Infrastructure/Migrations").rglob("*.cs")}
    found = sorted(name for name in names if pattern.fullmatch(name))
    require(found, "No migrations found in this checkout")
    return found


def runtime_grants():
    """Read the table grants CI proves against the same migrations, so the list has one source."""
    text = (ROOT / "scripts/ci/migration-integration.sh").read_text(encoding="utf-8")
    block = re.search(r"^grant_runtime_tables\(\) \{\n[^\n]*<<'SQL'\n(.*?)^SQL$", text, re.M | re.S)
    require(block, "Could not read grant_runtime_tables from scripts/ci/migration-integration.sh")
    grants, usage = {}, 0
    for statement in filter(None, (" ".join(part.split()) for part in block[1].split(";"))):
        if statement == "GRANT USAGE ON SCHEMA public TO tronee_runtime":
            usage += 1
            continue
        match = re.fullmatch(r'GRANT ((?:SELECT|INSERT|UPDATE|DELETE)(?:, (?:SELECT|INSERT|UPDATE|DELETE))*)'
                             r' ON TABLE ("\w+"(?:, "\w+")*) TO tronee_runtime', statement)
        require(match, f"Unexpected grant statement: {statement[:80]}")
        for table in re.findall(r'"(\w+)"', match[2]):
            require(table not in grants and table != HISTORY, f"Unexpected grant for table {table}")
            grants[table] = set(match[1].split(", "))
    require(usage == 1 and grants, "Incomplete runtime grants")
    return grants


# PostgreSQL. The container's local socket authenticates the operating system administrator.

@functools.cache
def postgres_id():
    info = container(DATA_PROJECT, "postgres")
    require(info["State"]["Status"] == "running", "PostgreSQL is not running")
    return info["Id"]


def pg(tool, *args, role=ADMIN, database=DATABASE, data=None, timeout=600):
    return docker("exec", "-i", "--user", "postgres", postgres_id(), tool, "-w", "-U", role,
                  "-l" if tool == "pg_dumpall" else "-d", database, *args,
                  data=data, timeout=timeout, label=f"{tool} as {role} on {database}")


def sql(text, *, role=ADMIN, database=DATABASE):
    return pg("psql", "-X", "-qAt", "-v", "ON_ERROR_STOP=1", "-v", "VERBOSITY=terse",
              role=role, database=database, data=text.encode()).decode().strip()


def tables(database=DATABASE):
    return set(sql("SELECT relname FROM pg_class WHERE relnamespace = 'public'::regnamespace "
                   "AND relkind IN ('r', 'p', 'v', 'm', 'f');", database=database).split())


def history(database=DATABASE):
    if HISTORY not in tables(database):
        return []
    return sql(f'SELECT "MigrationId" FROM "{HISTORY}" ORDER BY 1;', database=database).split()


def role_exists(role):
    return sql(f"SELECT count(*) FROM pg_roles WHERE rolname = '{role}';") == "1"


def check_role(role):
    require(sql(f"""SELECT count(*) FROM pg_roles r WHERE rolname = '{role}' AND rolcanlogin
        AND NOT (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls OR rolinherit)
        AND NOT EXISTS (SELECT FROM pg_auth_members WHERE member = r.oid);""") == "1",
            f"Role {role} is missing, has extra attributes or belongs to another role")


def scram(password):
    salt = secrets.token_bytes(16)
    salted = hashlib.pbkdf2_hmac("sha256", password.encode("ascii"), salt, 4096)
    stored = hashlib.sha256(hmac.digest(salted, b"Client Key", "sha256")).digest()
    server = hmac.digest(salted, b"Server Key", "sha256")
    encoded = [base64.b64encode(value).decode("ascii") for value in (salt, stored, server)]
    return f"SCRAM-SHA-256$4096:{encoded[0]}${encoded[1]}:{encoded[2]}"


def migrator_connection(runtime_connection, password):
    """Reuse the verified host, database and TLS settings with the migration identity."""
    parts = [part.split("=", 1) for part in runtime_connection.split(";") if part.strip()]
    require(all(len(part) == 2 for part in parts), "Unsupported ConnectionStrings__Postgres format")
    settings = {key.strip().lower(): value.strip() for key, value in parts}
    require(settings.get("host") == "postgres" and settings.get("database") == DATABASE
            and settings.get("ssl mode", "").lower() == "verifyfull"
            and settings.get("root certificate") == "/run/tronee/dev-ca.crt",
            "The API connection must use host postgres, database tronee, VerifyFull and the Development CA")
    kept = [f"{key.strip()}={value.strip()}" for key, value in parts
            if key.strip().lower() not in USER_KEYS | PASSWORD_KEYS | {"application name"}]
    return ";".join([*kept, f"Username={MIGRATOR}", f"Password={password}", "Application Name=tronee-dev-migrate"])


def actual_grants(database=DATABASE):
    """Every table except the migration history, with the privileges the runtime role really has."""
    values = ", ".join(f"('{privilege}')" for privilege in PRIVILEGES)
    rows = sql(f"""SELECT c.relname || '|' || p.name FROM pg_class c CROSS JOIN (VALUES {values}) p(name)
        WHERE c.relnamespace = 'public'::regnamespace AND c.relkind IN ('r', 'p', 'v', 'm', 'f')
        AND has_table_privilege('{RUNTIME}', c.oid, p.name);""", database=database).split()
    grants = {table: set() for table in tables(database) - {HISTORY}}
    for row in rows:
        table, privilege = row.split("|")
        grants.setdefault(table, set()).add(privilege)
    return grants


def apply_grants(grants, database=DATABASE):
    actual = tables(database) - {HISTORY}
    require(actual == set(grants),
            f"Tables without a reviewed grant: {sorted(actual - set(grants))}; "
            f"granted but absent: {sorted(set(grants) - actual)}")
    statements = [f"REVOKE ALL ON ALL TABLES IN SCHEMA public FROM {RUNTIME};",
                  f"GRANT USAGE ON SCHEMA public TO {RUNTIME};"]
    statements += [f'GRANT {", ".join(sorted(privileges))} ON TABLE "{table}" TO {RUNTIME};'
                   for table, privileges in sorted(grants.items()) if privileges]
    sql("BEGIN;\n" + "\n".join(statements) + "\nCOMMIT;", role=MIGRATOR, database=database)
    check_grants(grants, database)


def check_grants(grants, database=DATABASE):
    actual = actual_grants(database)
    require(actual == grants, "Runtime privileges differ from the expected list: "
            f"{sorted(t for t in actual.keys() | grants.keys() if actual.get(t) != grants.get(t))}")
    require(sql(f"""SELECT has_schema_privilege('{RUNTIME}', 'public', 'USAGE')
        AND NOT has_schema_privilege('{RUNTIME}', 'public', 'CREATE')
        AND NOT has_database_privilege('{RUNTIME}', current_database(), 'CREATE')
        AND NOT EXISTS (SELECT FROM pg_class WHERE relnamespace = 'public'::regnamespace
            AND relowner <> '{MIGRATOR}'::regrole);""", database=database) == "t",
            "The runtime role can change the schema, or an object has the wrong owner")


# Backup and restore

def dump_counts(dump):
    """Count rows inside the dump itself, so writes during the backup cannot skew the comparison."""
    text = pg_restore("--data-only", "-f", "-", data=dump)
    counts, current = {}, None
    for line in text.split(b"\n"):
        if current is None:
            match = re.match(rb'COPY public\."?(\w+)"? \(.*\) FROM stdin;$', line)
            if match:
                current = match[1].decode()
                counts[current] = 0
        elif line == b"\\.":
            current = None
        else:
            counts[current] += 1
    return counts


def pg_restore(*args, data):
    return docker("exec", "-i", "--user", "postgres", postgres_id(), "pg_restore", *args,
                  data=data, timeout=600, label="pg_restore")


def schema_dump(role, database=DATABASE):
    return pg("pg_dump", "--schema-only", "--no-owner", "--no-privileges", "--restrict-key=TroneeDevUpdate17",
              role=role, database=database)


def comparable_schema(text):
    """PostgreSQL rewrites text casts and grouping in CHECK expressions when it reloads a dump."""
    return re.sub(rb"::character varying|::text\[\]|::text|[()]", b"", text)


def backup(label):
    require(re.fullmatch(r"[a-z0-9][a-z0-9-]{0,40}", label), "Label: lowercase letters, digits and hyphens")
    check_disk()
    private_directory(BACKUPS)
    while list(BACKUPS.glob(f"{stamp()}-*")):
        time.sleep(0.2)  # Names sort by time, so two backups must not share a second.
    target = BACKUPS / f"{stamp()}-{label}"
    partial = target.with_name(target.name + ".partial")
    partial.mkdir(mode=0o700)
    role = MIGRATOR if role_exists(MIGRATOR) and tables() else ADMIN
    dump = pg("pg_dump", "--format=custom", role=role)
    files = {
        "database.dump": dump,
        "database.contents": pg_restore("--list", data=dump),
        "schema.sql": schema_dump(role),
        "roles.sql": pg("pg_dumpall", "--roles-only", "--no-role-passwords"),
        "grants.json": json.dumps({table: sorted(privileges) for table, privileges in actual_grants().items()},
                                  indent=2, sort_keys=True).encode(),
        "counts.json": json.dumps({"rows": dump_counts(dump), "migrations": history()}, indent=2).encode(),
    }
    running = {}
    for service in ("api", "web"):
        info = container(APPS, service, required=False)
        running[service] = info and {"id": info["Id"], "image": info["Config"]["Image"], "state": info["State"]["Status"]}
    files["containers.json"] = json.dumps(running, indent=2).encode()
    for path in (CONFIG / name for name in ("api.env", "edge.env", "migrator.env", "apps-tls.yaml", "dev-ca.crt")):
        if path.exists():
            files[path.name] = path.read_bytes()
    for name in ("manifest.json", "receipt.json"):
        if (RELEASES / "current" / name).exists():
            files[f"current-{name}"] = (RELEASES / "current" / name).read_bytes()
    # The key ring only grows. Copy it after the dump so it holds every key the dump needs.
    keyring = CONFIG / "keyring"
    if keyring.is_dir():
        files["keyring.tar"] = run(["/usr/bin/tar", "-C", CONFIG, "-cf", "-", "keyring"], label="Key ring archive")
    for name, data in files.items():
        write_private(partial / name, data)
    write_private(partial / "SHA256SUMS", "".join(
        f"{hashlib.sha256(data).hexdigest()}  {name}\n" for name, data in sorted(files.items())).encode())
    partial.rename(target)
    sync(BACKUPS)
    check_backup(target)
    say(f"Backup: {target} ({len(files)} files, {len(history())} migrations)")
    return target


def check_backup(directory):
    directory = Path(directory)
    require(directory.parent == BACKUPS and directory.is_dir() and not directory.name.endswith(".partial"),
            f"Expected a finished backup directory in {BACKUPS}")
    lines = (directory / "SHA256SUMS").read_text().splitlines()
    names = set()
    for line in lines:
        digest, name = line.split("  ", 1)
        require("/" not in name and hashlib.sha256((directory / name).read_bytes()).hexdigest() == digest,
                f"Backup checksum mismatch: {name}")
        names.add(name)
    missing = {"database.dump", "schema.sql", "counts.json", "grants.json", "api.env"} - names
    require(not missing, f"Backup is incomplete, missing {sorted(missing)}")
    return json.loads((directory / "counts.json").read_text())


def saved_grants(directory, counts):
    """The runtime grants of the backed-up release. This checkout can belong to another release."""
    grants = {table: set(names) for table, names in json.loads((Path(directory) / "grants.json").read_text()).items()}
    require(counts["migrations"], "This backup has no tables, so there is nothing to restore")
    require(set(grants) == set(counts["rows"]) - {HISTORY}, "grants.json and the dump list different tables")
    unsafe = sorted(table for table, names in grants.items() if names - {"SELECT", "INSERT", "UPDATE", "DELETE"})
    require(not unsafe and any(grants.values()), f"grants.json has no grants or unexpected privileges: {unsafe}")
    return grants


def restore_into(directory, prefix):
    """Restore a backup into a new database and prove it equals the source."""
    counts = check_backup(directory)
    grants = saved_grants(directory, counts)
    check_role(MIGRATOR)
    check_role(RUNTIME)
    database = f"tronee_{prefix}_{stamp().lower()}"
    sql(f"CREATE DATABASE {database} OWNER {ADMIN} TEMPLATE template0;", database="postgres")
    prepare_database(database)
    dump = (Path(directory) / "database.dump").read_bytes()
    pg("pg_restore", "--exit-on-error", "--single-transaction", "--no-owner", "--no-privileges",
       role=MIGRATOR, database=database, data=dump)
    require(history(database) == counts["migrations"], f"{database}: migration history differs")
    require(comparable_schema(schema_dump(MIGRATOR, database))
            == comparable_schema((Path(directory) / "schema.sql").read_bytes()),
            f"{database}: schema differs")
    actual = dump_counts(pg("pg_dump", "--format=custom", role=MIGRATOR, database=database))
    require(actual == counts["rows"], f"{database}: row counts differ")
    apply_grants(grants, database)
    say(f"Restored {sum(actual.values())} rows in {len(actual)} tables into {database}; "
        "schema, history, counts and runtime grants match")
    return database


def prepare_database(database):
    sql(f"""BEGIN;
GRANT CONNECT ON DATABASE {database} TO {MIGRATOR}, {RUNTIME};
REVOKE ALL ON DATABASE {database} FROM PUBLIC;
ALTER SCHEMA public OWNER TO {MIGRATOR};
REVOKE ALL ON SCHEMA public FROM PUBLIC;
GRANT USAGE ON SCHEMA public TO {RUNTIME};
COMMIT;""", database=database)


# Compose

def compose_environment(release):
    values = {"TRONEE_API_ENV_FILE": str(CONFIG / "api.env"), "COMPOSE_DISABLE_ENV_FILE": "1"}
    if release:
        values.update({f"TRONEE_{name.upper()}_IMAGE": image for name, image in release["images"].items()})
    if (CONFIG / "edge.env").exists():
        values.update(read_env(CONFIG / "edge.env"))
    return values


def apps_compose(release, *args, overlay=True, timeout=180):
    files = [ROOT / "infra/app/compose.yaml", ROOT / "infra/app/compose.dev.yaml", CONFIG / "apps-tls.yaml"]
    if overlay:
        files.append(ROOT / "infra/app/compose.dev-cloudflare.yaml")
    options = [item for file in files for item in ("-f", file)]
    return docker("compose", "-p", APPS, *options, *args, env=compose_environment(release),
                  timeout=timeout, label=f"Compose {APPS} {args[0]}")


def tunnel_compose(*args, timeout=120):
    values = compose_environment(None)
    files = [ROOT / "infra/app/compose.dev-tunnel.yaml"]
    if values.get("TRONEE_DEV_MAIL_HOSTNAME"):
        files.append(ROOT / "infra/app/compose.dev-mail-viewer.yaml")
    options = [item for file in files for item in ("-f", file)]
    return docker("compose", "-p", TUNNEL, *options, *args, env=values, timeout=timeout,
                  label=f"Compose {TUNNEL} {args[0]}")


def network(name):
    names = docker("network", "ls", "--format", "{{.Name}}").decode().split()
    return json.loads(docker("network", "inspect", name))[0] if name in names else None


def read_receipt(directory):
    release = json.loads((directory / "manifest.json").read_text())
    return release["revision"], json.loads((directory / "receipt.json").read_text()).get("previous_revision")


def receipt_migrations(directory):
    """The migrations a recorded release needs. The first Development receipt has none: 90c3ee93 reads no table."""
    return json.loads((directory / "receipt.json").read_text()).get("migrations", [])


def rollback_target(revision):
    """Return the receipt to go back to when `revision` is the release that must leave."""
    current = RELEASES / "current"
    running, previous = read_receipt(current)
    if running != revision:
        return current  # The deployment stopped before its receipt, so current is the last good release.
    require(previous and previous != running, f"No release was recorded before {running[:12]}")
    kept = [path for path in RELEASES.glob("previous-*") if read_receipt(path)[0] == previous]
    require(kept, f"The receipt of {previous[:12]} is missing")
    return max(kept, key=lambda path: path.name)


def record(release, web, api, migrations, previous=...):
    """Publish the verified receipt and keep the replaced one next to it."""
    current = RELEASES / "current"
    staged = RELEASES / f".next-{stamp()}"
    staged.mkdir(mode=0o700)
    replaced, before = read_receipt(current) if current.exists() else (None, None)
    # Repeating a release keeps its predecessor, so rollback never points at the release itself.
    repeated = replaced == release["revision"]
    if previous is ...:
        previous = before if repeated else replaced
    receipt = {"operator": os.environ.get("SUDO_USER", "root"), "release": release, "previous_revision": previous,
               "migrations": migrations, "containers": {"api": api, "web": web}, "verified_at_utc": stamp()}
    write_private(staged / "manifest.json", (json.dumps(release, sort_keys=True) + "\n").encode())
    write_private(staged / "receipt.json", (json.dumps(receipt, sort_keys=True) + "\n").encode())
    if current.exists():
        while list(RELEASES.glob(f"*-{stamp()}")):
            time.sleep(0.2)
        kept = RELEASES / f"{'repeated' if repeated else 'previous'}-{replaced[:12]}-{stamp()}"
        current.rename(kept)
        say(f"Replaced receipt: {kept}")
    staged.rename(current)
    sync(RELEASES)


# Phases

def phase_preflight(args):
    release = load_release(args.manifest, args.revision)
    check_checkout(args.revision)
    check_disk()
    check_images(release)
    for name in ("api.env", "apps-tls.yaml", "dev-ca.crt"):
        require((CONFIG / name).is_file(), f"Missing {CONFIG / name}")
    data = network(DATA_NETWORK)
    require(data and data["Internal"], f"{DATA_NETWORK} must exist and be internal")
    postgres = container(DATA_PROJECT, "postgres")
    require(postgres["State"].get("Health", {}).get("Status") == "healthy", "PostgreSQL is not healthy")
    current = json.loads((RELEASES / "current/manifest.json").read_text())
    for service in ("api", "web"):
        info = container(APPS, service)
        require(info["Config"]["Image"] == current["images"][service]
                and info["State"].get("Health", {}).get("Status") == "healthy",
                f"Running {service} is unhealthy or differs from the current receipt")
    applied, expected = history(), expected_migrations()
    require(applied == expected[:len(applied)], "The database has migrations this release does not know")
    runtime_grants()
    say(f"Current {current['revision'][:12]} -> new {args.revision[:12]}; "
        f"{len(expected) - len(applied)} pending migrations")


def phase_edge(args):
    path = CONFIG / "edge.env"
    require(not path.exists() or args.replace, f"{path} exists. Use --replace to change it")
    values = {
        "TRONEE_DEV_HOSTNAME": args.hostname,
        "TRONEE_DEV_APP_SUBNET": args.app_subnet,
        "TRONEE_DEV_WEB_IP": args.web_ip,
        "TRONEE_DEV_CLOUDFLARE_INGRESS_SUBNET": args.ingress_subnet,
        "TRONEE_DEV_CLOUDFLARED_IP": args.cloudflared_ip,
        "TRONEE_DEV_MAIL_INGRESS_SUBNET": args.mail_subnet,
        "TRONEE_DEV_R2_API_SUBNET": args.r2_api_subnet,
        "TRONEE_DEV_R2_EGRESS_SUBNET": args.r2_subnet,
        "TRONEE_DEV_TUNNEL_EGRESS_SUBNET": args.tunnel_subnet,
        "TRONEE_R2_ENDPOINT_HOST": args.r2_host or getpass.getpass("R2 endpoint host (hidden): ").strip(),
        "TRONEE_CLOUDFLARED_TOKEN_FILE": str(CONFIG / "cloudflared/tunnel.token"),
        "TRONEE_DEV_INGRESS_CONFIG_DIR": str(CONFIG / "trusted-ingress"),
        "TRONEE_DEV_R2_EGRESS_ALLOWLIST_FILE": str(CONFIG / "r2-egress-allowlist.conf"),
        "TRONEE_DEV_KEYRING_DIR": str(CONFIG / "keyring"),
    }
    if args.mail_hostname:
        values["TRONEE_DEV_MAIL_HOSTNAME"] = args.mail_hostname
    own = {APP_NETWORK, edge.ingress_network_name, f"{TUNNEL}_mail_ingress", f"{APPS}_r2_api", f"{APPS}_r2_egress",
           f"{TUNNEL}_cloudflare_egress"}
    used, own_subnets = list(args.existing_subnet), set()
    for name in docker("network", "ls", "--format", "{{.Name}}").decode().split():
        for config in (network(name)["IPAM"].get("Config") or []):
            subnet = config.get("Subnet", "")
            if "." in subnet:
                own_subnets.add(subnet) if name in own else used.append(subnet)
    for line in run(["/usr/sbin/ip", "-4", "route", "show"], label="Host routes").decode().splitlines():
        target = line.split()[0]
        if "/" in target and target not in own_subnets:
            used.append(target)
    edge.validate_overlay_env(values, existing_subnets=used)
    release = load_release(args.manifest, args.revision)
    uid = json.loads(docker("image", "inspect", release["images"]["api"]))[0]["Config"]["User"]
    require(re.fullmatch(r"[1-9]\d*", uid), f"API image user is not a numeric non-root UID: {uid}")

    ingress = CONFIG / "trusted-ingress"
    owned_directory(ingress, OWNER, 101, 0o750)
    write_private(ingress / "cloudflared.conf", edge.render_trusted_ingress(args.cloudflared_ip).encode(),
                  mode=0o440, group=101)
    write_private(CONFIG / "r2-egress-allowlist.conf",
                  edge.render_r2_allowlist(values["TRONEE_R2_ENDPOINT_HOST"]).encode(), mode=0o440, group=101)
    owned_directory(CONFIG / "keyring", int(uid), int(uid), 0o700)
    write_private(path, "".join(f"{key}={value}\n" for key, value in values.items()).encode())
    say(f"Wrote {path}, trusted ingress, R2 allowlist and key ring directory (UID {uid})")


def phase_configure(args):
    path = CONFIG / "api.env"
    current, overlay = read_env(path), read_env(CONFIG / "edge.env")
    values = {
        "ForwardedHeaders__KnownProxies__0": overlay["TRONEE_DEV_WEB_IP"],
        "Identity__KeyRingPath": "/run/tronee/keyring",
        "Notifications__WebOrigin": f"https://{overlay['TRONEE_DEV_HOSTNAME']}",
    }
    if not current.get("Identity__SigningKey"):
        values["Identity__SigningKey"] = base64.b64encode(secrets.token_bytes(48)).decode()
    if args.r2:
        require(args.media_bucket and args.private_bucket and args.media_url,
                "--r2 needs --media-bucket, --private-bucket and --media-url")
        key = getpass.getpass("R2 Access Key ID (hidden): ").strip()
        secret = getpass.getpass("R2 Secret Access Key (hidden): ").strip()
        require(re.fullmatch(r"[\x21-\x7e]+", key) and re.fullmatch(r"[\x21-\x7e]+", secret), "Empty or invalid R2 key")
        values["ObjectStorage__Endpoint"] = f"https://{overlay['TRONEE_R2_ENDPOINT_HOST']}"
        values["ObjectStorage__Public__BaseUrl"] = args.media_url
        for area, bucket in (("Public", args.media_bucket), ("Private", args.private_bucket)):
            values.update({f"ObjectStorage__{area}__Bucket": bucket,
                           f"ObjectStorage__{area}__AccessKeyId": key,
                           f"ObjectStorage__{area}__SecretAccessKey": secret})
    if args.email_from:
        values.update({"Email__Mode": "Smtp", "Email__From": args.email_from, "Smtp__Host": "mailpit",
                       "Smtp__Port": "1025", "Smtp__Security": "None"})
    if args.kyc_simulated:
        values["Kyc__Mode"] = "Simulated"
    # KYC stays off until its rollout, so only a present value is checked.
    edge.validate_api_env({"Kyc__Mode": "Simulated", **current, **values}, expected_web_ip=overlay["TRONEE_DEV_WEB_IP"],
                          expected_r2_host=overlay["TRONEE_R2_ENDPOINT_HOST"],
                          expected_dev_hostname=overlay["TRONEE_DEV_HOSTNAME"])
    update_env(path, values)
    say(f"Updated {path}: {', '.join(sorted(values))}. Values are not shown. Deploy to apply them")


def phase_backup(args):
    backup(args.label)


def phase_roles(_args):
    check_role(RUNTIME)
    foreign = sql(f"""SELECT count(*) FROM pg_class c JOIN pg_roles r ON r.oid = c.relowner
        WHERE c.relnamespace = 'public'::regnamespace AND r.rolname <> '{MIGRATOR}';""")
    require(foreign == "0", f"{foreign} objects in schema public have another owner. Ask the TL first")
    path = CONFIG / "migrator.env"
    exists = role_exists(MIGRATOR)
    if path.exists():
        password = re.search(r"(?:^|;)Password=([0-9a-f]{64})(?:;|$)", read_env(path)["ConnectionStrings__Postgres"])
        require(password, f"{path} has an unexpected format")
        password = password[1]
    else:
        require(not exists, f"Role {MIGRATOR} exists but {path} is missing. Restore the file from the last backup")
        password = secrets.token_hex(32)
        connection = migrator_connection(read_env(CONFIG / "api.env")["ConnectionStrings__Postgres"], password)
        write_private(path, f"ConnectionStrings__Postgres={connection}\n".encode())
    if not exists:
        # The server receives only the SCRAM verifier, so its log can never hold the password.
        sql(f"""BEGIN;
SET LOCAL log_statement = 'none';
CREATE ROLE {MIGRATOR} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT NOREPLICATION NOBYPASSRLS
    PASSWORD '{scram(password)}';
COMMIT;""")
    prepare_database(DATABASE)
    check_role(MIGRATOR)
    check_role(RUNTIME)
    require(sql("SELECT nspowner::regrole FROM pg_namespace WHERE nspname = 'public';") == MIGRATOR,
            "Schema public has the wrong owner")
    say(f"Role {MIGRATOR}: {'already present' if exists else 'created'}, password only in {path}. "
        f"{RUNTIME} keeps its password and cannot change the schema")


def run_operator(release, *command, role=MIGRATOR):
    """Run one API operator command on the data network only. It receives no secret but its connection string."""
    name = "tronee-dev-operator"
    setting, environment = "ConnectionStrings__Postgres", None
    credentials = ("--env-file", CONFIG / "migrator.env")
    if role == RUNTIME:
        credentials, environment = ("--env", setting), {setting: read_env(CONFIG / "api.env")[setting]}
    try:
        return docker(
            "run", "--rm", "--name", name, "--network", DATA_NETWORK, "--read-only",
            "--tmpfs", "/tmp:rw,nosuid,nodev,noexec,size=64m", "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges:true", *credentials,
            "--mount", f"type=bind,src={CONFIG / 'dev-ca.crt'},dst=/run/tronee/dev-ca.crt,readonly",
            release["images"]["api"], *command, env=environment, timeout=300, label=f"API {command[0]}").decode().strip()
    except Stop:
        # A lost client can leave the container running. Stop only this one.
        subprocess.run([DOCKER, "stop", "--time", "10", name], capture_output=True, timeout=30)
        raise


def operator_release(args):
    release = load_release(args.manifest, args.revision)
    check_checkout(args.revision)
    check_images(release)
    require(history() == expected_migrations(), "Run the migrate phase first")
    return release


def phase_create_admin(args):
    say(run_operator(operator_release(args), "--create-first-admin", "--email", args.email,
                     "--permissions", args.permissions, "--reason", args.reason, role=RUNTIME))


def phase_reset_admin_mfa(args):
    say(run_operator(operator_release(args), "--reset-admin-mfa", "--email", args.email,
                     "--reason", args.reason, role=RUNTIME))


def phase_demo_template(args):
    say(run_operator(operator_release(args), "--create-demo-contract-template"))


def phase_service_types(args):
    say(run_operator(operator_release(args), "--create-billing-service-types"))


def phase_amenities(args):
    say(run_operator(operator_release(args), "--create-amenities"))


def phase_import_units(args):
    release = operator_release(args)
    source = ROOT / "src/Tronee.Api" / UNITS
    require(source.is_file(), "This release has no administrative unit import")
    require(sql('SELECT count(*) FROM "RentalProperties";') == "0" or args.allow_existing_properties,
            "Properties already exist. Ask the TL before importing again")
    result = run_operator(release, "--import-administrative-units", f"/app/{UNITS}")
    manifest = json.loads(source.read_text(encoding="utf-8"))
    actual = sql("""SELECT (SELECT count(*) FROM "AdministrativeProvinces" WHERE "IsActive") || '|' ||
        (SELECT count(*) FROM "AdministrativeWards" WHERE "IsActive");""")
    require(actual == f"{manifest['provinceCount']}|{manifest['wardCount']}", f"Unexpected active units: {actual}")
    say(f"{result}\nActive provinces|wards: {actual}, as in the manifest")


def phase_migrate(args):
    release = load_release(args.manifest, args.revision)
    check_checkout(args.revision)
    check_images(release)
    check_role(MIGRATOR)
    expected, applied = expected_migrations(), history()
    require(applied == expected[:len(applied)], "The database has migrations this release does not know")
    recent = [path for path in BACKUPS.glob("*") if not path.name.endswith(".partial")
              and time.time() - path.stat().st_mtime < 6 * 3600]
    require(recent, "No finished backup in the last 6 hours. Run the backup phase first")
    require(check_backup(max(recent, key=lambda item: item.name))["migrations"] == applied,
            "The latest backup was taken at another schema version")
    run_operator(release, "--migrate-database")
    require(history() == expected, "Migration history does not match this release")
    apply_grants(runtime_grants())
    say(f"Migrations: {len(applied)} -> {len(expected)}. Runtime grants match {len(runtime_grants())} tables")


def phase_check_db(_args):
    check_role(MIGRATOR)
    check_role(RUNTIME)
    require(history() == expected_migrations(), "Migration history does not match this checkout")
    check_grants(runtime_grants())
    say(f"Database: {len(history())} migrations, grants exact for {len(runtime_grants())} tables, roles least-privilege")


def phase_rollback(args):
    target = rollback_target(args.revision)
    args.manifest = target / "manifest.json"
    args.revision, previous = read_receipt(target)
    args.recreate_network = True
    needed = receipt_migrations(target)
    missing = sorted(set(needed) - set(history()))
    require(not missing, f"The database lacks migrations that {args.revision[:12]} needs: {', '.join(missing)}. "
            "Nothing was changed. Restore a backup taken while that release was running")
    say(f"Rolling back to {args.revision}")
    deploy(args, needed, previous)


def phase_deploy(args):
    check_checkout(args.revision)
    migrations = expected_migrations()
    require(history() == migrations, "Run the migrate phase before deploying this release")
    deploy(args, migrations)


def deploy(args, migrations, previous=...):
    release = load_release(args.manifest, args.revision)
    check_disk()
    check_images(release)
    overlay = not args.without_overlay
    if overlay:
        edge.validate_edge_env_file(CONFIG / "edge.env")
    services = ["r2-egress", "api", "web"] if overlay else ["api", "web"]
    apps_compose(release, "config", "--quiet", overlay=overlay)
    if overlay:
        # Fetch the pinned proxy image while the current release still runs.
        apps_compose(release, "pull", "r2-egress", timeout=600)
    existing = network(APP_NETWORK)
    subnets = [item.get("Subnet") for item in (existing or {}).get("IPAM", {}).get("Config") or []]
    wanted = compose_environment(release).get("TRONEE_DEV_APP_SUBNET")
    changed = existing and ((subnets != [wanted]) if overlay else (wanted in subnets))
    require(not changed or args.recreate_network,
            f"Network {APP_NETWORK} must be recreated ({subnets}), which stops DEV for a few minutes. "
            "Add --recreate-network to continue")
    started = time.monotonic()
    if changed:
        # The tunnel holds the ingress network, so it leaves first. Volumes and tronee-dev_private stay.
        if container(TUNNEL, "cloudflared", required=False):
            tunnel_compose("down", "--remove-orphans")
            say("Tunnel stopped. Start it again with the tunnel phase")
        apps_compose(release, "down", "--remove-orphans", overlay=(CONFIG / "edge.env").exists())
        require(network(DATA_NETWORK), f"{DATA_NETWORK} disappeared")
    # Nginx reads its mounted files only at start, so an unchanged release must restart too.
    apps_compose(release, "up", "--detach", "--wait", "--wait-timeout", "150", "--no-build", "--pull", "never",
                 "--force-recreate", "--remove-orphans", *services, overlay=overlay, timeout=240)
    web, api = container(APPS, "web"), container(APPS, "api")
    if overlay:
        require(web["NetworkSettings"]["Networks"][APP_NETWORK]["IPAddress"] == wanted_ip(), "Web has the wrong fixed IP")
        check_trusted_ingress(web["Id"])
    say(run(["/usr/bin/bash", ROOT / "infra/delivery/verify-running.sh", args.manifest, args.revision],
            env=compose_environment(release), timeout=120, label="Release verification").decode().strip())
    record(release, web["Id"], api["Id"], migrations, previous)
    say(f"Deployed {args.revision[:12]} in {time.monotonic() - started:.0f}s")


def check_trusted_ingress(web):
    """Nginx skips an unreadable wildcard include without an error, so read the file as the Web user."""
    path = f"{trusted_ingress_mount}/cloudflared.conf"
    mounted = docker("exec", web, "cat", path, label="Web cannot read the trusted ingress file")
    require(mounted == (CONFIG / "trusted-ingress/cloudflared.conf").read_bytes(),
            f"Web sees another trusted ingress file at {path}")


def wanted_ip():
    return read_env(CONFIG / "edge.env")["TRONEE_DEV_WEB_IP"]


def phase_tunnel(args):
    if args.stop:
        if container(TUNNEL, "cloudflared", required=False):
            tunnel_compose("down", "--remove-orphans")
        say("Tunnel stopped. DEV is closed to the Internet, the applications keep running")
        return
    token = CONFIG / "cloudflared/tunnel.token"
    if not token.exists() or args.new_token:
        value = getpass.getpass("Tunnel token (hidden): ").strip()
        require(re.fullmatch(r"[A-Za-z0-9+/_=-]{80,}", value), "This does not look like a tunnel token")
        owned_directory(token.parent, OWNER, 65532, 0o750)
        write_private(token, value.encode() + b"\n", mode=0o440, group=65532)
    web = container(APPS, "web")
    require(web["State"].get("Health", {}).get("Status") == "healthy"
            and edge.ingress_network_name in web["NetworkSettings"]["Networks"],
            "Deploy the applications with the overlay first")
    services = ["cloudflared"]
    if read_env(CONFIG / "edge.env").get("TRONEE_DEV_MAIL_HOSTNAME"):
        services.append("mail-viewer")
    tunnel_compose("config", "--quiet")
    tunnel_compose("pull", *services, timeout=600)
    tunnel_compose("up", "--detach", "--wait", "--wait-timeout", "60", "--remove-orphans", "--no-build",
                   "--pull", "never", *services)
    identifier = container(TUNNEL, "cloudflared")["Id"]
    for _ in range(20):
        logs = subprocess.run([DOCKER, "logs", "--since", "5m", identifier], capture_output=True, timeout=30)
        text = (logs.stdout + logs.stderr).decode("utf-8", "replace")
        connections = [line for line in text.splitlines() if "Registered tunnel connection" in line]
        if connections:
            protocols = sorted(set(re.findall(r"protocol=(\w+)", "\n".join(connections))))
            say(f"Tunnel connected: {len(connections)} connections, protocol {', '.join(protocols) or 'not logged'}")
            return
        time.sleep(3)
    raise Stop("cloudflared did not register a connection within 60s. Check outbound TCP 7844 and the token")


def phase_rehearse(args):
    check_disk()
    database = restore_into(args.backup, "restore")
    # Only the scratch database created a moment ago is dropped.
    sql(f"DROP DATABASE {database};", database="postgres")
    say(f"Dropped scratch database {database}. The live database was only read")


def phase_restore_db(args):
    require(args.confirm == DATABASE, f"Add --confirm {DATABASE} after the PO approves this restore")
    check_disk()
    counts = check_backup(args.backup)
    saved_grants(args.backup, counts)
    for service in ("web", "api"):
        info = container(APPS, service, required=False)
        if info and info["State"]["Status"] == "running":
            docker("stop", "--time", "30", info["Id"], timeout=60)
    say("API and Web stopped")
    backup("before-restore")
    restored = restore_into(args.backup, "restored")
    kept = f"tronee_before_{stamp().lower()}"
    for attempt in range(10):
        try:
            sql(f"""SELECT pg_terminate_backend(pid) FROM pg_stat_activity
    WHERE datname IN ('{DATABASE}', '{restored}') AND pid <> pg_backend_pid();
BEGIN;
ALTER DATABASE {DATABASE} RENAME TO {kept};
ALTER DATABASE {restored} RENAME TO {DATABASE};
COMMIT;""", database="postgres")
            break
        except Stop:
            if attempt == 9:
                raise
            time.sleep(1)
    require(history() == counts["migrations"], "Restored database has the wrong migration history")
    say(f"Database restored. The replaced data is kept in {kept}")
    backup("after-restore")
    say("API and Web are still stopped. Start the matching release now")


def parser():
    main = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    phases = main.add_subparsers(dest="phase", required=True)

    def phase(name, handler, *, release=False, text=""):
        command = phases.add_parser(name, help=text)
        command.set_defaults(handler=handler)
        if release:
            command.add_argument("manifest", type=Path)
            command.add_argument("revision")
        return command

    phase("preflight", phase_preflight, release=True, text="Read-only checks")
    command = phase("edge", phase_edge, release=True, text="Write edge.env and the files the overlay mounts")
    command.add_argument("--hostname", required=True)
    command.add_argument("--mail-hostname")
    command.add_argument("--r2-host")
    for name, default in (("app-subnet", "172.30.20.0/28"), ("web-ip", "172.30.20.10"),
                          ("ingress-subnet", "172.30.21.0/28"), ("cloudflared-ip", "172.30.21.10"),
                          ("mail-subnet", "172.30.22.0/28"), ("r2-subnet", "172.30.23.0/28"),
                          ("tunnel-subnet", "172.30.24.0/28"), ("r2-api-subnet", "172.30.25.0/28")):
        command.add_argument(f"--{name}", default=default)
    command.add_argument("--existing-subnet", action="append", default=[], help="For example the VPC range")
    command.add_argument("--replace", action="store_true")
    command = phase("configure", phase_configure, text="Update api.env without showing values")
    command.add_argument("--r2", action="store_true")
    command.add_argument("--media-bucket")
    command.add_argument("--private-bucket")
    command.add_argument("--media-url")
    command.add_argument("--email-from")
    command.add_argument("--kyc-simulated", action="store_true")
    phase("backup", phase_backup, text="Database, key ring, configuration and receipts").add_argument("label")
    phase("roles", phase_roles, text="Create the migration role once")
    phase("migrate", phase_migrate, release=True, text="Apply migrations and exact runtime grants")
    command = phase("import-units", phase_import_units, release=True, text="Load provinces and wards")
    command.add_argument("--allow-existing-properties", action="store_true")
    phase("demo-template", phase_demo_template, release=True, text="Create the contract template record of the demo")
    phase("service-types", phase_service_types, release=True, text="Add the missing billing service types")
    phase("amenities", phase_amenities, release=True, text="Add the missing amenities")
    command = phase("create-admin", phase_create_admin, release=True, text="Turn a verified account into the first Admin")
    command.add_argument("--email", required=True)
    command.add_argument("--permissions", default="property-review,landlord-verification")
    command.add_argument("--reason", required=True)
    command = phase("reset-admin-mfa", phase_reset_admin_mfa, release=True, text="Remove the MFA of an Admin who lost it")
    command.add_argument("--email", required=True)
    command.add_argument("--reason", required=True)
    phase("check-db", phase_check_db, text="Check history, grants and roles")
    command = phase("deploy", phase_deploy, release=True, text="Start the applications of a release")
    command.add_argument("--recreate-network", action="store_true")
    command.add_argument("--without-overlay", action="store_true")
    command = phase("rollback", phase_rollback, text="Go back to the release before REVISION, database unchanged")
    command.add_argument("revision", help="The release that must leave")
    command.add_argument("--without-overlay", action="store_true")
    command = phase("tunnel", phase_tunnel, text="Start or stop cloudflared and the mail page")
    command.add_argument("--stop", action="store_true")
    command.add_argument("--new-token", action="store_true")
    phase("rehearse", phase_rehearse, text="Restore a backup into a scratch database").add_argument("backup", type=Path)
    command = phase("restore-db", phase_restore_db, text="Replace the live database with a backup")
    command.add_argument("backup", type=Path)
    command.add_argument("--confirm")
    return main


def main(argv=None):
    args = parser().parse_args(argv)
    os.umask(0o077)
    try:
        require(os.geteuid() == OWNER, "Run with sudo")
        require(socket.gethostname().split(".")[0] == "tronee-dev", "Wrong host")
        with locked():
            args.handler(args)
    except (Stop, ValueError, KeyError, OSError, json.JSONDecodeError) as error:
        print(f"STOP {args.phase}: {error}", file=sys.stderr, flush=True)
        return 1
    except KeyboardInterrupt:
        print(f"STOP {args.phase}: interrupted. Check the state before running it again", file=sys.stderr)
        return 1
    say(f"OK {args.phase}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

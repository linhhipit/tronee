"""Unit tests for dev-update.py without Docker, root or a database."""

import base64
import importlib.util
import itertools
import json
import os
from pathlib import Path
import re
import stat
import tempfile
import unittest
from unittest.mock import patch

import test_dev_cloudflare as samples


spec = importlib.util.spec_from_file_location("dev_update", Path(__file__).with_name("dev-update.py"))
dev = importlib.util.module_from_spec(spec)
spec.loader.exec_module(dev)

CONNECTION = ("Host=postgres;Port=5432;Database=tronee;Username=tronee_dev_app;Password=<synthetic>;"
              "SSL Mode=VerifyFull;Root Certificate=/run/tronee/dev-ca.crt;Application Name=tronee-dev-apps")
OLD, NEW, LATER = "a" * 40, "b" * 40, "c" * 40


def release(revision):
    return {"schema": 1, "revision": revision, "images": {
        service: f"ghcr.io/linhhipit/tronee-{service}@sha256:{revision[0] * 64}" for service in ("api", "web")}}


class DevUpdateTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.config = self.root / "config"
        self.config.mkdir()
        self.output = []
        for name, value in {
            "CONFIG": self.config, "RELEASES": self.root / "releases", "BACKUPS": self.root / "backups",
            "LOCK": self.root / "lock", "OWNER": os.getuid(), "say": self.output.append,
            "stamp": map("20270101T{:06d}Z".format, itertools.count()).__next__,
        }.items():
            patcher = patch.object(dev, name, value)
            patcher.start()
            self.addCleanup(patcher.stop)

    def private(self, name, values):
        path = self.config / name
        path.touch(0o600)
        path.write_text("".join(f"{key}={value}\n" for key, value in values.items()))
        return path

    def test_grants_come_from_the_ci_script_and_cover_every_entity_table(self):
        grants = dev.runtime_grants()
        self.assertEqual(grants["AdministrativeWards"], {"SELECT"})
        self.assertEqual(grants["AuthUsers"], {"SELECT", "INSERT", "UPDATE", "DELETE"})
        catalog = (dev.ROOT / "scripts/ci/migration-checks.sh").read_text()
        block = re.search(r"expected_tables text\[\] := ARRAY\[(.*?)\];", catalog, re.S)[1]
        self.assertEqual(set(grants) | {dev.HISTORY}, set(re.findall(r"'(\w+)'", block)))

    def test_grants_reject_statements_outside_the_reviewed_shape(self):
        script = self.root / "scripts/ci/migration-integration.sh"
        script.parent.mkdir(parents=True)
        original = (dev.ROOT / "scripts/ci/migration-integration.sh").read_text()
        for bad in ('GRANT ALL ON TABLE "Rooms" TO tronee_runtime;', 'GRANT SELECT ON TABLE "Rooms" TO PUBLIC;',
                    'GRANT SELECT ON TABLE "Rooms" TO tronee_runtime;'):
            script.write_text(original.replace("GRANT USAGE ON SCHEMA public TO tronee_runtime;",
                                               "GRANT USAGE ON SCHEMA public TO tronee_runtime;\n" + bad))
            with patch.object(dev, "ROOT", self.root), self.assertRaises(dev.Stop, msg=bad):
                dev.runtime_grants()

    def test_expected_migrations_match_the_history_ci_checks(self):
        text = (dev.ROOT / "scripts/ci/migration-checks.sh").read_text()
        self.assertEqual(dev.expected_migrations(), sorted(set(re.findall(r"'(\d{14}_\w+)'", text))))

    def test_migrator_connection_changes_only_the_identity(self):
        result = dev.migrator_connection(CONNECTION, "f" * 64)
        before, after = (dict(part.split("=", 1) for part in text.split(";")) for text in (CONNECTION, result))
        self.assertEqual({key for key in before if before[key] != after[key]}, {"Username", "Password", "Application Name"})
        self.assertEqual((after["Username"], after["Password"]), ("tronee_dev_migrator", "f" * 64))
        self.assertNotIn("tronee_dev_app", result)
        self.assertNotIn("synthetic", result)
        for change in (("VerifyFull", "Disable"), ("Host=postgres", "Host=other"), ("Database=tronee", "Database=x")):
            with self.assertRaises(dev.Stop):
                dev.migrator_connection(CONNECTION.replace(*change), "f" * 64)

    def test_scram_verifier_hides_the_password_and_has_postgres_format(self):
        verifier = dev.scram("synthetic-password")
        self.assertRegex(verifier, r"^SCRAM-SHA-256\$4096:[A-Za-z0-9+/=]{24}\$[A-Za-z0-9+/=]{44}:[A-Za-z0-9+/=]{44}$")
        self.assertNotIn("synthetic-password", verifier)

    def test_dump_counts_ignore_text_that_looks_like_copy_syntax(self):
        dump = b'COPY public."Rooms" ("Id", "Name") FROM stdin;\n1\tCOPY public.x (a) FROM stdin;\n2\tb\n\\.\n' \
               b'\nCOPY public."Empty" ("Id") FROM stdin;\n\\.\n'
        with patch.object(dev, "pg_restore", return_value=dump):
            self.assertEqual(dev.dump_counts(b""), {"Rooms": 2, "Empty": 0})

    def test_schema_comparison_accepts_rewritten_casts_only(self):
        source = b"CHECK (((\"S\")::text = ANY ((ARRAY['A'::character varying, 'B'::character varying])::text[])))"
        reloaded = b"CHECK (((\"S\")::text = ANY (ARRAY[('A'::character varying)::text, ('B'::character varying)::text])))"
        self.assertEqual(dev.comparable_schema(source), dev.comparable_schema(reloaded))
        self.assertNotEqual(dev.comparable_schema(source), dev.comparable_schema(reloaded.replace(b"'B'", b"'C'")))

    def configure(self, *arguments, answers=("synthetic-id", "synthetic-secret")):
        with patch.object(dev.getpass, "getpass", side_effect=answers), \
                patch.object(dev.socket, "gethostname", return_value="tronee-dev"):
            return dev.main(["configure", *arguments])

    def test_configure_keeps_other_settings_and_never_prints_values(self):
        self.private("edge.env", samples.sample_env())
        api = self.private("api.env", {"ConnectionStrings__Postgres": CONNECTION, "SSL_CERT_FILE": "/run/tronee/dev-ca.crt"})
        r2 = ("--r2", "--media-bucket", "example-media", "--private-bucket", "example-private",
              "--media-url", "https://media.example.invalid")
        self.assertEqual(self.configure(*r2), 0)
        first = dev.read_env(api)
        self.assertEqual(first["ConnectionStrings__Postgres"], CONNECTION)
        self.assertGreaterEqual(len(base64.b64decode(first["Identity__SigningKey"], validate=True)), 32)
        self.assertNotIn("Kyc__Mode", first)
        self.assertNotIn("Email__Mode", first)
        self.assertEqual(self.configure("--email-from", "no-reply@example.invalid", "--kyc-simulated"), 0)
        second = dev.read_env(api)
        self.assertEqual(second["Identity__SigningKey"], first["Identity__SigningKey"])
        self.assertEqual((second["Email__Mode"], second["Smtp__Security"], second["Kyc__Mode"]),
                         ("Smtp", "None", "Simulated"))
        self.assertEqual(api.stat().st_mode & 0o777, 0o600)
        # Without the flag a present value stays, and a removed one is neither required nor added again.
        self.assertEqual(self.configure(), 0)
        self.assertEqual(dev.read_env(api)["Kyc__Mode"], "Simulated")
        self.private("api.env", {key: value for key, value in second.items() if not key.startswith("Kyc__")})
        self.assertEqual(self.configure(), 0)
        self.assertNotIn("Kyc__Mode", dev.read_env(api))
        shown = "\n".join(self.output)
        for hidden in ("synthetic", first["Identity__SigningKey"]):
            self.assertNotIn(hidden, shown)

    def test_configure_refuses_incomplete_storage_and_leaves_the_file_unchanged(self):
        self.private("edge.env", samples.sample_env())
        api = self.private("api.env", {"ConnectionStrings__Postgres": CONNECTION})
        before = api.read_bytes()
        self.assertEqual(self.configure(), 1)
        self.assertEqual(self.configure("--r2"), 1)
        self.assertEqual(api.read_bytes(), before)

    def test_record_keeps_the_previous_receipt(self):
        dev.RELEASES.mkdir()
        dev.record(release(OLD), "web-1", "api-1", ["m"])
        dev.record(release(NEW), "web-2", "api-2", ["m"])
        self.assertEqual(json.loads((dev.RELEASES / "current/manifest.json").read_text()), release(NEW))
        self.assertEqual(json.loads((dev.RELEASES / "current/receipt.json").read_text())["previous_revision"], OLD)
        (kept,) = dev.RELEASES.glob(f"previous-{OLD[:12]}-*")
        self.assertEqual(json.loads((kept / "manifest.json").read_text()), release(OLD))

    def test_edge_repairs_directory_modes_under_a_strict_umask(self):
        owners = {}
        values = samples.sample_env()
        arguments = ["edge", "manifest", NEW, "--hostname", values["TRONEE_DEV_HOSTNAME"],
                     "--r2-host", values["TRONEE_R2_ENDPOINT_HOST"]]
        previous = os.umask(0o077)
        self.addCleanup(os.umask, previous)

        def run_edge(*extra):
            with patch.object(dev, "load_release", return_value=release(NEW)), \
                    patch.object(dev, "docker", side_effect=lambda *a, **_: b"" if a[0] == "network"
                                 else b'[{"Config": {"User": "1654"}}]'), \
                    patch.object(dev, "run", return_value=b"default via 192.0.2.1 dev eth0\n"), \
                    patch.object(dev.os, "chown", side_effect=lambda path, *ids: owners.update({Path(path).name: ids})), \
                    patch.object(dev.os, "fchown"), \
                    patch.object(dev.socket, "gethostname", return_value="tronee-dev"):
                return dev.main([*arguments, *extra])

        def mode(name):
            return stat.S_IMODE((self.config / name).stat().st_mode)

        for extra in ((), ("--replace",)):  # New directories, then existing ones with the broken mode.
            owners.clear()
            self.assertEqual(run_edge(*extra), 0)
            self.assertEqual((mode("trusted-ingress"), mode("keyring")), (0o750, 0o700))
            self.assertEqual(owners, {"trusted-ingress": (dev.OWNER, 101), "keyring": (1654, 1654)})
            self.assertEqual((mode("trusted-ingress/cloudflared.conf"), mode("r2-egress-allowlist.conf"),
                              mode("edge.env")), (0o440, 0o440, 0o600))
            (self.config / "trusted-ingress").chmod(0o700)

    def test_tunnel_token_directory_is_repaired_under_a_strict_umask(self):
        (self.config / "cloudflared").mkdir(mode=0o700)
        with patch.object(dev.getpass, "getpass", return_value="x" * 100), patch.object(dev.os, "chown") as chown, \
                patch.object(dev.os, "fchown"), patch.object(dev, "container", side_effect=dev.Stop("stop here")), \
                patch.object(dev.socket, "gethostname", return_value="tronee-dev"):
            self.addCleanup(os.umask, os.umask(0o077))
            self.assertEqual(dev.main(["tunnel"]), 1)
        chown.assert_called_once_with(self.config / "cloudflared", dev.OWNER, 65532)
        self.assertEqual(stat.S_IMODE((self.config / "cloudflared").stat().st_mode), 0o750)
        self.assertEqual(stat.S_IMODE((self.config / "cloudflared/tunnel.token").stat().st_mode), 0o440)

    def test_rollback_skips_a_repeated_release(self):
        dev.RELEASES.mkdir()
        for revision in (OLD, NEW, NEW):
            dev.record(release(revision), "web", "api", ["m"])
        self.assertEqual(dev.read_receipt(dev.rollback_target(NEW)), (OLD, None))
        self.assertEqual(len(list(dev.RELEASES.glob("repeated-*"))), 1)

    def test_rollback_after_a_failed_deploy_uses_the_current_receipt(self):
        dev.RELEASES.mkdir()
        dev.record(release(OLD), "web", "api", ["m"])
        dev.record(release(NEW), "web", "api", ["m"])
        self.assertEqual(dev.rollback_target(LATER), dev.RELEASES / "current")

    def test_rollback_walks_back_and_never_returns_to_the_release_that_left(self):
        self.assertEqual(self.deploy("172.30.20.0/28", revision=OLD)[0], 0)
        for revision in (NEW, LATER):
            self.assertEqual(self.deploy("172.30.20.0/28", revision=revision)[0], 0)
        for leaving, expected in ((LATER, NEW), (LATER, NEW), (NEW, OLD)):  # The second call repeats a rollback.
            self.assertEqual(self.deploy("172.30.20.0/28", phase=("rollback", leaving), revision=expected)[0], 0)
            self.assertEqual(dev.read_receipt(dev.RELEASES / "current")[0], expected)
        self.assertEqual(self.deploy("172.30.20.0/28", phase=("rollback", OLD), revision=OLD)[0], 1)

    def test_rollback_stops_when_the_database_is_older_than_the_target(self):
        for revision, applied in ((OLD, ["m1"]), (NEW, ["m1", "m2"]), (LATER, ["m1", "m2", "m3"])):
            self.assertEqual(self.deploy("172.30.20.0/28", revision=revision, applied=applied)[0], 0)
        # before-wave-2 was restored: it has the schema of the first release only.
        code, calls = self.deploy("172.30.20.0/28", phase=("rollback", LATER), revision=NEW, applied=["m1"])
        self.assertEqual((code, calls), (1, []))
        self.assertEqual(dev.read_receipt(dev.RELEASES / "current")[0], LATER)
        # before-wave-3, or a database that is newer than the target, is fine.
        for applied in (["m1", "m2"], ["m1", "m2", "m3"]):
            self.assertEqual(self.deploy("172.30.20.0/28", phase=("rollback", LATER), revision=NEW, applied=applied)[0], 0)
            # The receipt keeps what the release needs, not what the database happens to have.
            self.assertEqual(dev.receipt_migrations(dev.RELEASES / "current"), ["m1", "m2"])

    def test_rollback_from_the_third_release_to_the_first_and_its_backup(self):
        """The order in section 6.1 of docs/runbooks/dev-update.md."""
        def roll_back(leaving, target, applied):
            code, calls = self.deploy("172.30.20.0/28", phase=("rollback", leaving), revision=target, applied=applied)
            return code, bool(calls), dev.read_receipt(dev.RELEASES / "current")[0]

        first, latest = ["m1"], ["m1", "m2", "m3"]
        for revision, applied in ((OLD, first), (NEW, ["m1", "m2"]), (LATER, latest)):
            self.assertEqual(self.deploy("172.30.20.0/28", revision=revision, applied=applied)[0], 0)
        # Restoring the first backup before the images go back stops without a change.
        self.assertEqual(roll_back(LATER, NEW, first), (1, False, LATER))
        self.assertEqual(roll_back(LATER, NEW, latest), (0, True, NEW))
        self.assertEqual(roll_back(NEW, OLD, latest), (0, True, OLD))
        # The older release cannot be deployed on the newer schema, but the same rollback starts it again.
        self.assertEqual(self.deploy("172.30.20.0/28", revision=OLD, applied=latest, expected=first), (1, []))
        for applied in (latest, first):  # The second one follows restore-db with after-wave-1 or before-wave-2.
            self.assertEqual(roll_back(NEW, OLD, applied), (0, True, OLD))

    def test_rollback_accepts_the_first_development_receipt_without_migrations(self):
        current = dev.RELEASES / "current"
        current.mkdir(parents=True)
        (current / "manifest.json").write_text(json.dumps(release(OLD)))
        (current / "receipt.json").write_text("{}")
        self.assertEqual(self.deploy("172.30.20.0/28", phase=("rollback", NEW), revision=OLD, applied=[])[0], 0)

    def operate(self, *arguments, applied=("m",), result=b"done\n"):
        self.private("api.env", {"ConnectionStrings__Postgres": CONNECTION, "Identity__SigningKey": "<signing>"})
        with patch.object(dev, "load_release", return_value=release(NEW)), patch.object(dev, "check_images"), \
                patch.object(dev, "check_checkout"), patch.object(dev, "history", return_value=list(applied)), \
                patch.object(dev, "expected_migrations", return_value=["m"]), \
                patch.object(dev, "docker", side_effect=[result]) as docker, \
                patch.object(dev.subprocess, "run") as stop, \
                patch.object(dev.socket, "gethostname", return_value="tronee-dev"):
            return dev.main([arguments[0], "manifest", NEW, *arguments[1:]]), docker.call_args, stop.call_args

    def test_admin_commands_use_the_runtime_role_and_no_other_secret(self):
        who = ("--email", "admin@example.invalid")
        for phase, expected in (
                ("create-admin", ("--create-first-admin", *who, "--permissions", "property-review,landlord-verification")),
                ("reset-admin-mfa", ("--reset-admin-mfa", *who))):
            code, call, _ = self.operate(phase, *who, "--reason", "Demo reason")
            self.assertEqual((code, self.output[-2:]), (0, ["done", f"OK {phase}"]))
            image = call.args.index(release(NEW)["images"]["api"])
            self.assertEqual(call.args[image + 1:], (*expected, "--reason", "Demo reason"))
            self.assertEqual(call.kwargs["env"], {"ConnectionStrings__Postgres": CONNECTION})
            self.assertEqual(call.args[call.args.index("--env") + 1], "ConnectionStrings__Postgres")
            self.assertNotIn("--env-file", call.args)
            self.assertNotIn("<s", " ".join(map(str, call.args)))

    def test_catalog_commands_use_the_migration_role(self):
        for phase, command in (("demo-template", "--create-demo-contract-template"),
                               ("service-types", "--create-billing-service-types"),
                               ("amenities", "--create-amenities")):
            with self.subTest(phase):
                code, call, _ = self.operate(phase)
                self.assertEqual((code, call.args[-1]), (0, command))
                self.assertEqual(call.args[call.args.index("--env-file") + 1], self.config / "migrator.env")
                self.assertNotIn("--env", call.args)
                self.assertIsNone(call.kwargs["env"])

    def test_operator_phases_stop_on_an_old_schema_or_a_refused_command(self):
        code, call, _ = self.operate("demo-template", applied=())
        self.assertEqual((code, call), (1, None))
        code, _, stop = self.operate("reset-admin-mfa", "--email", "a@example.invalid", "--reason", "x",
                                     result=dev.Stop("refused"))
        self.assertEqual((code, stop.args[0][1], stop.args[0][-1]), (1, "stop", "tronee-dev-operator"))

    def test_deploy_requires_the_checkout_and_schema_of_the_release(self):
        for options in ({"head": OLD}, {"expected": ["m", "next"]}):
            self.assertEqual(self.deploy("172.30.20.0/28", **options), (1, []))

    def test_deploy_stops_before_the_receipt_when_web_cannot_read_the_trusted_ingress_file(self):
        for seen in (dev.Stop("Permission denied"), b"another file"):
            code, calls = self.deploy("172.30.20.0/28", ingress=seen)
            self.assertEqual((code, calls[-1][0]), (1, "up"))
            self.assertIn("--force-recreate", calls[-1][2])
            self.assertFalse((dev.RELEASES / "current").exists())
        code, _ = self.deploy("172.30.20.0/28", "--without-overlay", "--recreate-network", ingress=dev.Stop("not used"))
        self.assertEqual(code, 0)

    def deploy(self, subnet, *arguments, up=None, revision=NEW, ingress=b"trusted", phase=None,
               applied=("m",), expected=None, head=None):
        self.private("edge.env", samples.sample_env())
        dev.RELEASES.mkdir(exist_ok=True)
        (self.config / "trusted-ingress").mkdir(exist_ok=True)
        (self.config / "trusted-ingress/cloudflared.conf").write_bytes(b"trusted")
        calls = []
        web = {"Id": "w", "NetworkSettings": {"Networks": {dev.APP_NETWORK: {"IPAddress": "172.30.20.10"}}}}

        def compose(_release, action, *rest, overlay=True, **_options):
            calls.append((action, overlay, rest))
            if action == "up" and up:
                raise up

        with patch.object(dev, "load_release", return_value=release(revision)), patch.object(dev, "check_images"), \
                patch.object(dev, "check_disk"), patch.object(dev, "history", return_value=list(applied)), \
                patch.object(dev, "expected_migrations", return_value=expected or list(applied)), \
                patch.object(dev, "apps_compose", side_effect=compose), \
                patch.object(dev, "tunnel_compose", side_effect=lambda *a, **_: calls.append(("tunnel", a))), \
                patch.object(dev, "container", return_value=web), \
                patch.object(dev, "docker", side_effect=[ingress]), \
                patch.object(dev, "network", return_value={"IPAM": {"Config": [{"Subnet": subnet}]}}), \
                patch.object(dev, "run", side_effect=lambda command, **_: ((head or revision) if "rev-parse" in command else "ok").encode()), \
                patch.object(dev.socket, "gethostname", return_value="tronee-dev"):
            return dev.main([*(phase or ("deploy", "manifest", revision)), *arguments]), calls

    def test_deploy_recreates_the_network_only_with_consent_and_stops_the_tunnel_first(self):
        code, calls = self.deploy("172.20.0.0/16")
        self.assertEqual((code, [call[0] for call in calls]), (1, ["config", "pull"]))
        code, calls = self.deploy("172.20.0.0/16", "--recreate-network")
        self.assertEqual((code, [call[0] for call in calls]), (0, ["config", "pull", "tunnel", "down", "up"]))
        self.assertNotIn("--volumes", str(calls))
        code, calls = self.deploy("172.30.20.0/28", revision=OLD)
        self.assertEqual((code, [call[0] for call in calls]), (0, ["config", "pull", "up"]))

    def test_failed_deploy_does_not_publish_a_receipt(self):
        code, _ = self.deploy("172.30.20.0/28", up=dev.Stop("unhealthy"))
        self.assertEqual(code, 1)
        self.assertFalse((dev.RELEASES / "current").exists())

    def test_low_disk_and_held_lock_stop_before_any_change(self):
        with patch.object(dev, "MIN_FREE_BYTES", 1 << 62), self.assertRaisesRegex(dev.Stop, "GB free"):
            dev.check_disk()
        with dev.locked(), self.assertRaisesRegex(dev.Stop, "lock is held"):
            with dev.locked():
                self.fail("The second session must not get the lock")

    def test_backup_check_detects_a_changed_file(self):
        backup = dev.BACKUPS / "20270101T000000Z-example"
        backup.mkdir(parents=True)
        lines = []
        for name in ("database.dump", "schema.sql", "counts.json", "grants.json", "api.env"):
            (backup / name).write_text('{"rows": {}, "migrations": []}')
            lines.append(f"{dev.hashlib.sha256((backup / name).read_bytes()).hexdigest()}  {name}\n")
        (backup / "SHA256SUMS").write_text("".join(lines))
        self.assertEqual(dev.check_backup(backup)["migrations"], [])
        (backup / "database.dump").write_text("changed")
        with self.assertRaisesRegex(dev.Stop, "checksum mismatch"):
            dev.check_backup(backup)

    def test_restore_rejects_missing_or_unsafe_grants(self):
        backup = dev.BACKUPS / "20270101T000000Z-example"
        backup.mkdir(parents=True)
        counts = {"rows": {"Rooms": 1, dev.HISTORY: 1}, "migrations": ["m"]}
        for bad in ({}, {"Rooms": []}, {"Rooms": ["TRUNCATE"]}, {"Rooms": ["SELECT"], "Other": ["SELECT"]}):
            (backup / "grants.json").write_text(json.dumps(bad))
            with self.assertRaises(dev.Stop, msg=bad):
                dev.saved_grants(backup, counts)
        (backup / "grants.json").write_text('{"Rooms": ["SELECT", "INSERT"]}')
        self.assertEqual(dev.saved_grants(backup, counts), {"Rooms": {"SELECT", "INSERT"}})
        (backup / "grants.json").unlink()
        (backup / "SHA256SUMS").write_text("")
        with self.assertRaisesRegex(dev.Stop, "grants.json"):
            dev.check_backup(backup)


if __name__ == "__main__":
    unittest.main()

"""Unit tests for dev-update.py without Docker, root or a database."""

import base64
import importlib.util
import json
import os
from pathlib import Path
import re
import tempfile
import unittest
from unittest.mock import patch

import test_dev_cloudflare as samples


spec = importlib.util.spec_from_file_location("dev_update", Path(__file__).with_name("dev-update.py"))
dev = importlib.util.module_from_spec(spec)
spec.loader.exec_module(dev)

CONNECTION = ("Host=postgres;Port=5432;Database=tronee;Username=tronee_dev_app;Password=<synthetic>;"
              "SSL Mode=VerifyFull;Root Certificate=/run/tronee/dev-ca.crt;Application Name=tronee-dev-apps")
OLD, NEW = "a" * 40, "b" * 40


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
        dev.record(release(OLD), "web-1", "api-1")
        dev.record(release(NEW), "web-2", "api-2")
        self.assertEqual(json.loads((dev.RELEASES / "current/manifest.json").read_text()), release(NEW))
        self.assertEqual(json.loads((dev.RELEASES / "current/receipt.json").read_text())["previous_revision"], OLD)
        (kept,) = dev.RELEASES.glob(f"previous-{OLD[:12]}-*")
        self.assertEqual(json.loads((kept / "manifest.json").read_text()), release(OLD))

    def deploy(self, subnet, *arguments, up=None, revision=NEW):
        self.private("edge.env", samples.sample_env())
        dev.RELEASES.mkdir(exist_ok=True)
        calls = []
        web = {"Id": "w", "NetworkSettings": {"Networks": {dev.APP_NETWORK: {"IPAddress": "172.30.20.10"}}}}

        def compose(_release, action, *rest, overlay=True, **_options):
            calls.append((action, overlay, rest))
            if action == "up" and up:
                raise up

        with patch.object(dev, "load_release", return_value=release(revision)), patch.object(dev, "check_images"), \
                patch.object(dev, "check_disk"), patch.object(dev, "history", return_value=["m"]), \
                patch.object(dev, "expected_migrations", return_value=["m"]), \
                patch.object(dev, "apps_compose", side_effect=compose), \
                patch.object(dev, "tunnel_compose", side_effect=lambda *a, **_: calls.append(("tunnel", a))), \
                patch.object(dev, "container", return_value=web), \
                patch.object(dev, "network", return_value={"IPAM": {"Config": [{"Subnet": subnet}]}}), \
                patch.object(dev, "run", side_effect=lambda command, **_: (NEW if "rev-parse" in command else "ok").encode()), \
                patch.object(dev.socket, "gethostname", return_value="tronee-dev"):
            return dev.main(["deploy", "manifest", revision, *arguments]), calls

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
        for name in ("database.dump", "schema.sql", "counts.json", "api.env"):
            (backup / name).write_text('{"rows": {}, "migrations": []}')
            lines.append(f"{dev.hashlib.sha256((backup / name).read_bytes()).hexdigest()}  {name}\n")
        (backup / "SHA256SUMS").write_text("".join(lines))
        self.assertEqual(dev.check_backup(backup)["migrations"], [])
        (backup / "database.dump").write_text("changed")
        with self.assertRaisesRegex(dev.Stop, "checksum mismatch"):
            dev.check_backup(backup)


if __name__ == "__main__":
    unittest.main()

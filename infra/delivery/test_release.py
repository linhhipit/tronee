import hashlib
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tarfile
import tempfile
import unittest

DELIVERY = Path(__file__).resolve().parent
REPO = "ghcr.io/linhhipit/tronee"
CURRENT = "a" * 40
KNOWN_GOOD = "b" * 40

GITHUB_FIXTURE = """#!/usr/bin/env python3
import json
import os
import sys

args = sys.argv[1:]
assert args[0] == "api"
revision = "a" * 40
other = "b" * 40
mode = os.environ["SCENARIO"]
repo = "linhhipit/tronee"
if any("/git/ref/heads/develop" in arg for arg in args):
    print(other if mode == "stale" else revision)
elif any(arg.endswith("/pulls") for arg in args):
    print("[]")
    print(json.dumps([{"merged_at": "a timestamp", "merge_commit_sha": revision,
                      "base": {"ref": "main" if mode == "wrong-base" else "develop",
                               "repo": {"full_name": repo}}}]))
elif any("workflows/" in arg for arg in args):
    assert "head_sha=" + revision in args
    assert "branch=develop" in args and "event=push" in args
    print(json.dumps({"workflow_runs": [
        {"head_sha": other if mode == "wrong-ci-sha" else revision, "head_branch": "develop",
         "event": "push", "head_repository": {"full_name": repo}, "id": 42,
         "status": "completed", "conclusion": "failure" if mode == "failed-ci" else "success"}]}))
elif any("actions/runs/42/jobs?filter=latest" in arg for arg in args):
    print(json.dumps({"jobs": [{"conclusion": "skipped" if mode == "skipped-ci" else "success"}]}))
else:
    raise AssertionError(args)
"""

DOCKER_FIXTURE = """#!/usr/bin/env python3
import json
import os
from pathlib import Path
import sys

args = sys.argv[1:]
mode = os.environ["SCENARIO"]
revision = os.environ["FIXTURE_REVISION"]
if args[0] == "compose":
    app = Path(os.environ["FIXTURE_APP_DIR"])
    assert args[:9] == [
        "compose", "-p", "tronee-dev-apps",
        "-f", str(app / "compose.yaml"),
        "-f", str(app / "compose.dev.yaml"),
        "-f", "/etc/tronee-apps/development/apps-tls.yaml",
    ], args
    command = args[9:]
    if command[:2] == ["ps", "-q"] and command[2:] in (["api"], ["web"]):
        print(("a" if command[2] == "api" else "b") * 64)
    elif command[:8] == ["exec", "-T", "web", "wget", "-T", "6", "-q", "-O"]:
        output, url = command[8:]
        origin = "http://127.0.0.1:8080"
        assert url.startswith(origin + "/"), url
        route = url.removeprefix(origin)
        assert route in {"/", "/health/live", "/health/ready", "/thong-bao", "/_revision"}, route
        assert output == ("-" if route in {"/health/live", "/health/ready", "/_revision"} else "/dev/null"), command
        if route == "/_revision":
            print("b" * 40 if mode == "stale-web" else revision)
        elif (route, mode) in {("/health/live", "not-live"), ("/thong-bao", "notice-route-down")}:
            sys.exit(1)
        elif route == "/health/live":
            print("<html>app</html>" if mode == "live-spa-fallback" else json.dumps({"status": "healthy"}))
        elif route == "/health/ready":
            if mode == "empty-readiness":
                sys.exit(0)
            if mode == "ambiguous-readiness":
                print(json.dumps({"status": "unhealthy"}))
            if mode == "unready":
                sys.exit(1)
            if mode == "readiness-spa-fallback":
                print("<!doctype html><title>Tronee</title>")
            else:
                print(json.dumps({"status": "unhealthy" if mode == "unhealthy-readiness-body" else "healthy"}))
    else:
        raise AssertionError(args)
elif args[0] == "inspect":
    if "{{.Image}}" in args:
        print(args[-1])
    elif "{{.State.Health.Status}}" in args:
        print("unhealthy" if mode == "unhealthy" else "healthy")
    else:
        assert args[:3] == ["inspect", "--type=container", "--format"], args
        assert len(args) == 5 and args[-1] == "a" * 64, args
        assert 'eq .Destination "/run/tronee/dev-ca.crt"' in args[3], args
        assert "println .Type .Source .RW" in args[3], args
        if mode != "missing-ca-mount":
            mount_type = "volume" if mode == "wrong-ca-type" else "bind"
            source = "/bad/dev-ca.crt" if mode == "wrong-ca-source" else "/etc/tronee-apps/development/dev-ca.crt"
            writable = "true" if mode == "writable-ca-mount" else "false"
            print(mount_type, source, writable)
elif args[:2] == ["image", "inspect"]:
    if "{{json .RepoDigests}}" in args:
        service = "api" if args[-1].startswith("a") else "web"
        digest = ("d" if mode == "wrong-digest" else "c") * 64
        print(json.dumps([f"ghcr.io/linhhipit/tronee-{service}@sha256:{digest}"]))
    else:
        print("b" * 40 if mode == "wrong-label" else revision)
else:
    raise AssertionError(args)
"""


def manifest(revision, digest_digit):
    return {"schema": 1, "revision": revision, "images": {
        service: f"{REPO}-{service}@sha256:{digest_digit * 64}"
        for service in ("api", "web")
    }}


def fixture_archive(path, revision, corrupt_layer=False):
    with tarfile.open(path, "w") as archive:
        def add_file(path, data):
            header = tarfile.TarInfo(path)
            header.size = len(data)
            archive.addfile(header, io.BytesIO(data))

        def add_blob(expected, actual=None):
            checksum = hashlib.sha256(expected).hexdigest()
            add_file("blobs/sha256/" + checksum, expected if actual is None else actual)
            return {"size": len(expected), "digest": "sha256:" + checksum}

        config = add_blob(json.dumps({
            "os": "linux", "architecture": "amd64",
            "config": {"Labels": {"org.opencontainers.image.revision": revision}},
        }).encode())
        layer = add_blob(b"layer", b"LATer" if corrupt_layer else None)
        image = add_blob(json.dumps({"config": config, "layers": [layer]}).encode())
        image["mediaType"] = "application/vnd.oci.image.manifest.v1+json"
        add_file("index.json", json.dumps({"manifests": [image]}).encode())


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)
        self.current = self.directory / "current.json"
        self.known_good = self.directory / "known-good.json"
        self.current.write_text(json.dumps(manifest(CURRENT, "c")))
        self.known_good.write_text(json.dumps(manifest(KNOWN_GOOD, "d")))

    def release(self, *arguments):
        return subprocess.run([sys.executable, str(DELIVERY / "release.py"), *arguments],
                              capture_output=True, text=True, check=False)

    def test_rollback_is_deterministic(self):
        arguments = ("plan-rollback", self.current, self.known_good, CURRENT, KNOWN_GOOD)
        first = self.release(*arguments)
        self.assertEqual(first.returncode, 0, first.stderr)
        self.assertEqual(first.stdout, self.release(*arguments).stdout)
        self.assertEqual(json.loads(first.stdout)["target"], manifest(KNOWN_GOOD, "d"))

    def test_rollback_rejects_stale_history_and_current_target(self):
        self.assertNotEqual(self.release("plan-rollback", self.current, self.known_good,
                                        KNOWN_GOOD, CURRENT).returncode, 0)
        self.assertNotEqual(self.release("plan-rollback", self.current, self.current,
                                        CURRENT, CURRENT).returncode, 0)

    def test_release_rejects_mutable_or_foreign_images(self):
        for invalid in (f"{REPO}-api:latest", "ghcr.io/other/app@sha256:" + "c" * 64):
            with self.subTest(invalid=invalid):
                candidate = manifest(CURRENT, "c")
                candidate["images"]["api"] = invalid
                self.current.write_text(json.dumps(candidate))
                self.assertNotEqual(self.release("select", self.current, CURRENT).returncode, 0)

    def test_archive_rejects_wrong_revision_and_corruption(self):
        fixture_archive(self.directory / "api.oci.tar", CURRENT)
        web = self.directory / "web.oci.tar"
        fixture_archive(web, CURRENT)
        self.assertEqual(self.release("from-archives", self.directory, CURRENT).returncode, 0)
        fixture_archive(web, KNOWN_GOOD)
        self.assertIn("revision label mismatch",
                      self.release("from-archives", self.directory, CURRENT).stderr)
        fixture_archive(web, CURRENT, corrupt_layer=True)
        self.assertIn("blob checksum mismatch",
                      self.release("from-archives", self.directory, CURRENT).stderr)

    def test_github_gate_requires_exact_successful_integration(self):
        fixture = self.directory / "gh"
        fixture.write_text(GITHUB_FIXTURE)
        fixture.chmod(0o700)
        command = ["bash", str(DELIVERY / "check-github-candidate.sh"), "linhhipit/tronee", CURRENT]
        env = os.environ | {"PATH": str(self.directory) + os.pathsep + os.environ["PATH"]}
        for scenario in ("valid", "stale", "wrong-base", "wrong-ci-sha", "failed-ci", "skipped-ci"):
            with self.subTest(scenario=scenario):
                result = subprocess.run([*command, "ci.yml security.yml"],
                                        env=env | {"SCENARIO": scenario}, check=False,
                                        capture_output=True, text=True)
                self.assertEqual(result.returncode == 0, scenario == "valid", result.stderr)
        result = subprocess.run([*command, "security.yml"], env=env | {"SCENARIO": "valid"},
                                check=False, capture_output=True, text=True)
        self.assertNotEqual(result.returncode, 0)

    def test_runtime_verifier_requires_tls_mount_digest_health_routes_and_revision(self):
        fixture = self.directory / "docker"
        fixture.write_text(DOCKER_FIXTURE)
        fixture.chmod(0o700)
        command = ["bash", str(DELIVERY / "verify-running.sh"), self.current, CURRENT]
        env = os.environ | {"PATH": str(self.directory) + os.pathsep + os.environ["PATH"],
                            "FIXTURE_REVISION": CURRENT,
                            "FIXTURE_APP_DIR": str(DELIVERY / "../app")}
        mount_failures = ("missing-ca-mount", "wrong-ca-source", "writable-ca-mount", "wrong-ca-type")
        readiness_failures = ("unready", "readiness-spa-fallback", "unhealthy-readiness-body",
                              "empty-readiness", "ambiguous-readiness")
        for scenario in ("valid", "wrong-digest", "wrong-label", "unhealthy", "not-live",
                         "live-spa-fallback", "notice-route-down", "stale-web", *mount_failures, *readiness_failures):
            with self.subTest(scenario=scenario):
                result = subprocess.run(command, env=env | {"SCENARIO": scenario}, check=False,
                                        capture_output=True, text=True)
                self.assertEqual(result.returncode == 0, scenario == "valid", result.stderr)
                self.assertEqual("Web revision verified." in result.stdout, scenario == "valid")
                self.assertNotIn("AssertionError", result.stderr)
                if scenario in mount_failures:
                    self.assertIn("approved read-only Development CA bind mount", result.stderr)
                if scenario in readiness_failures:
                    self.assertIn("API readiness failed", result.stderr)


if __name__ == "__main__":
    unittest.main()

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
REQUIRED_WORKFLOWS = "ci.yml e2e.yml mobile-ci.yml security.yml"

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
attempt = 2
jobs_by_workflow = {
    "ci.yml": (42, ["backend", "web"]),
    "e2e.yml": (43, ["browser-harness"]),
    "mobile-ci.yml": (44, ["mobile-javascript"]),
    "security.yml": (45, ["security"]),
}
if any("/git/ref/heads/develop" in arg for arg in args):
    print(other if mode == "stale" else revision)
elif any(arg.endswith("/pulls") for arg in args):
    print("[]")
    print(json.dumps([{"merged_at": "a timestamp", "merge_commit_sha": revision,
                      "base": {"ref": "main" if mode == "wrong-base" else "develop",
                               "repo": {"full_name": repo}},
                      "head": {"repo": {"full_name": "fork/tronee"
                                        if mode in ("fork-head", "r1-repro1") else repo}}}]))
elif any("workflows/" in arg for arg in args):
    assert "head_sha=" + revision in args
    assert "branch=develop" in args and "event=push" in args
    endpoint = next(arg for arg in args if "/workflows/" in arg)
    run_id, _ = jobs_by_workflow[endpoint.split("/")[-2]]
    print(json.dumps({"workflow_runs": [
        {"head_sha": other if mode == "wrong-ci-sha" else revision, "head_branch": "develop",
         "event": "push", "head_repository": {"full_name": repo},
         "id": "invalid" if mode == "invalid-run-id" else run_id,
         "run_attempt": 0 if mode == "invalid-attempt" else attempt,
         "status": "completed", "conclusion": "failure" if mode == "failed-ci" else "success"}]}))
elif any(arg.endswith("/jobs") for arg in args):
    endpoint = next(arg for arg in args if arg.endswith("/jobs"))
    run, attempt_segment, attempt_value, _ = endpoint.split("/")[-4:]
    assert attempt_segment == "attempts" and attempt_value == str(attempt)
    run_id = int(run)
    names = next(names for identifier, names in jobs_by_workflow.values() if identifier == run_id)
    if run_id == 42:
        names = {
            "missing-web": ["backend"],
            "renamed-web": ["backend", "unrelated"],
            "duplicate-web": ["backend", "web", "web"],
        }.get(mode, names)
    if run_id == 44 and mode == "renamed-mobile":
        names = ["unrelated"]
    if run_id == 45 and mode == "missing-security":
        names = []
    conclusion = "skipped" if mode == "skipped-ci" else "success"
    if not names:
        print(json.dumps({"jobs": []}))
    for name in names:
        step = {"name": "Verify and record checked-out SHA", "status": "completed",
                "conclusion": "failure" if mode == "failed-checkout-step" else "success"}
        steps = [] if mode in ("missing-checkout-step", "r1-repro1") else [step]
        if mode == "duplicate-checkout-step":
            steps.append(step)
        job = {"name": name, "conclusion": conclusion,
               "status": "in_progress" if mode in ("running-job", "r1-repro1") else "completed",
               "head_sha": "f" * 40 if mode in ("wrong-job-sha", "r1-repro1") else revision,
               "run_id": run_id + 1 if mode == "wrong-job-run" else run_id,
               "steps": steps}
        if mode != "no-job-attempt-field":
            job["run_attempt"] = attempt + 1 if mode in ("wrong-job-attempt", "r1-repro1") else attempt
        print(json.dumps({"jobs": [job]}))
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

    def github_gate(self, scenario, workflows=REQUIRED_WORKFLOWS):
        fixture = self.directory / "gh"
        fixture.write_text(GITHUB_FIXTURE)
        fixture.chmod(0o700)
        command = ["bash", str(DELIVERY / "check-github-candidate.sh"), "linhhipit/tronee", CURRENT, workflows]
        env = os.environ | {"PATH": str(self.directory) + os.pathsep + os.environ["PATH"],
                            "SCENARIO": scenario}
        return subprocess.run(command, env=env, check=False, capture_output=True, text=True)

    def test_github_gate_requires_exact_successful_integration(self):
        job_failures = {
            "skipped-ci": "ci.yml",
            "missing-web": "ci.yml",
            "renamed-web": "ci.yml",
            "duplicate-web": "ci.yml",
            "renamed-mobile": "mobile-ci.yml",
            "missing-security": "security.yml",
        }
        for scenario in ("valid", "stale", "wrong-base", "wrong-ci-sha", "failed-ci", "skipped-ci",
                         "missing-web", "renamed-web", "duplicate-web", "renamed-mobile",
                         "missing-security"):
            with self.subTest(scenario=scenario):
                result = self.github_gate(scenario)
                self.assertEqual(result.returncode == 0, scenario == "valid", result.stderr)
                if scenario in job_failures:
                    self.assertIn(f"required job in {job_failures[scenario]} run", result.stderr)
        for workflows in ("security.yml", "ci.yml security.yml"):
            with self.subTest(workflows=workflows):
                result = self.github_gate("valid", workflows)
                self.assertEqual(result.returncode, 2)

    def test_github_gate_rejects_mismatched_run_and_job_metadata(self):
        for scenario in ("fork-head", "invalid-run-id", "invalid-attempt", "running-job",
                         "wrong-job-sha", "wrong-job-run", "wrong-job-attempt",
                         "missing-checkout-step", "failed-checkout-step", "duplicate-checkout-step"):
            with self.subTest(scenario=scenario):
                result = self.github_gate(scenario)
                self.assertEqual(result.returncode, 1, result.stderr)
                self.assertNotIn("Verified", result.stdout)
                if scenario == "invalid-run-id":
                    self.assertIn("numeric ID and attempt", result.stderr)
                if scenario == "invalid-attempt":
                    self.assertIn("Invalid run ID or attempt", result.stderr)

    def test_github_gate_rejects_r1_repro1(self):
        result = self.github_gate("r1-repro1")
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertNotIn("Verified", result.stdout)

    def test_github_gate_accepts_attempt_scoped_jobs_without_attempt_field(self):
        result = self.github_gate("no-job-attempt-field")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("run 42 attempt 2", result.stdout)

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

import contextlib
import fcntl
import importlib.util
import io
import json
import os
from pathlib import Path
import signal
import subprocess
import tempfile
import unittest
from unittest.mock import patch


spec = importlib.util.spec_from_file_location("first_dev", Path(__file__).with_name("first-dev.py"))
RELEASE = importlib.util.module_from_spec(spec)
spec.loader.exec_module(RELEASE)
REVISION = "a" * 40
SERVICES = ("api", "web")
REFS = {
    name: f"ghcr.io/linhhipit/tronee-{name}@sha256:{digit * 64}"
    for name, digit in zip(SERVICES, ("b", "c"))
}
IMAGE_IDS = {"api": "sha256:" + "d" * 64, "web": "sha256:" + "e" * 64}
CONTAINER_IDS = {"api": "1" * 64, "web": "2" * 64}
REAL_RUN = subprocess.run


class FirstDevTest(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.dev = self.root / "development"
        self.dev.mkdir()
        self.lock = self.root / "tronee-dev-bootstrap.lock"
        self.done = self.root / "DONE"
        for path in (self.done, self.dev / "api.env", self.dev / "apps-tls.yaml", self.dev / "dev-ca.crt"):
            path.touch(mode=0o600, exist_ok=False)
        self.manifest = self.root / "approved release.json"
        self.approval = {"schema": 1, "revision": REVISION, "images": REFS}
        self.manifest.write_text(json.dumps(self.approval), encoding="utf-8")
        self.manifest.chmod(0o600)
        self.sidecar = self.root / "first-approval.json"
        self.metadata = {"operator": "dev_admin", "pr": 11, "checks": [1, 2, 3, 4, 5], "release": self.approval}
        self.sidecar.write_text(json.dumps(self.metadata))
        self.sidecar.chmod(0o600)
        self.events = []
        self.containers = {}
        self.states = {}
        self.fail_at = set()
        self.interrupt_at = None
        self.handlers = {}
        self.image_revision = REVISION
        self.first_digest = REFS["api"]
        self.image_volumes = None
        self.omit_volumes = False
        self.network = "bridge true false isolated"
        self.health = {"api": ["running healthy"], "web": ["running healthy"]}
        self.enterContext(patch.object(RELEASE.socket, "gethostname", return_value="tronee-dev"))
        self.writable_ca = False
        self.late_container = None

        self.enterContext(patch.multiple(RELEASE, RUN=self.root, LOCK=self.lock, TLS_DONE=self.done, DEV=self.dev))
        uid = os.geteuid()
        self.enterContext(patch.object(RELEASE, "ROOT_UID", uid))
        self.enterContext(patch.object(RELEASE.os, "geteuid", return_value=0))
        self.enterContext(patch.object(RELEASE.signal, "signal", side_effect=self.handlers.__setitem__))
        self.enterContext(patch.object(RELEASE.subprocess, "run", side_effect=self.command))

    def command(self, argv, **settings):
        env = settings["env"]
        self.assertEqual({name: env[name] for name in env if not name.endswith("_IMAGE")}, {
            "PATH": "/usr/bin:/bin",
            "LC_ALL": "C",
            "HOME": env["DOCKER_CONFIG"],
            "DOCKER_CONFIG": env["DOCKER_CONFIG"],
            "DOCKER_HOST": "unix:///var/run/docker.sock",
            "COMPOSE_DISABLE_ENV_FILE": "1",
            "TRONEE_API_ENV_FILE": str(self.dev / "api.env"),
        })
        self.assertEqual(Path(env["HOME"]).parent, self.root)
        self.assertTrue(settings["check"] and settings["start_new_session"])
        self.assertGreater(settings["timeout"], 0)
        self.assertEqual(settings["stderr"], subprocess.DEVNULL)
        with self.lock.open("rb") as other:
            with self.assertRaises(BlockingIOError):
                fcntl.flock(other, fcntl.LOCK_EX | fcntl.LOCK_NB)

        if argv[0] == "/usr/bin/python3":
            self.events.append("manifest")
            return REAL_RUN(argv, **settings)
        if argv[0] == "/usr/bin/bash":
            self.assertEqual(argv[1], str(RELEASE.DELIVERY / "verify-running.sh"))
            self.assertEqual(argv[3], REVISION)
            self.assertEqual(json.loads(Path(argv[2]).read_text(encoding="utf-8")), self.approval)
            self.assertEqual(env["TRONEE_API_IMAGE"], REFS["api"])
            self.assertEqual(env["TRONEE_WEB_IMAGE"], REFS["web"])
            return self.response("verify", "secret-fixture-output")

        self.assertEqual(argv[0], "/usr/bin/docker")
        args = argv[1:]
        if args[:2] == ["image", "inspect"]:
            self.assertEqual(args[2], "--format")
            name = next(name for name in SERVICES if args[4] == REFS[name])
            if self.omit_volumes:
                # Docker treats .Config.Volumes as an error when the key is absent.
                if args[3].splitlines()[-1] != '{{json (index .Config "Volumes")}}':
                    raise subprocess.CalledProcessError(1, argv)
            digests = [self.first_digest if name == "api" else REFS[name]]
            return self.response(f"image-{name}",
                                 "\n".join([IMAGE_IDS[name], self.image_revision, json.dumps(digests),
                                            json.dumps(self.image_volumes)]))
        if args[:2] == ["network", "inspect"]:
            self.assertEqual(args[-1], "tronee-dev_private")
            return self.response("network", self.network)
        if args[:2] == ["container", "ls"]:
            self.assertEqual(args[2:], ["--all", "--no-trunc", "--quiet", "--filter",
                                        "label=com.docker.compose.project=tronee-dev-apps"])
            return self.response("inventory", "\n".join(self.containers))
        if args[:2] == ["container", "start"]:
            name = self.containers[args[-1]]
            self.assertEqual(args[2:], [CONTAINER_IDS[name]])
            self.assertEqual(self.states[args[-1]], "created")
            self.states[args[-1]] = "running"
            return self.response(f"start-{name}")
        if args[:2] == ["container", "inspect"]:
            container = args[-1]
            name = self.containers[container]
            if args[3] == "{{.State.Status}}":
                return self.response(f"state-{name}", self.states[container])
            if ".State.Health" in args[3]:
                return self.response(f"health-{name}", self.health[name].pop(0))
            self.assertIn('com.docker.compose.oneoff', args[3])
            image = IMAGE_IDS.get(name, IMAGE_IDS["api"])
            return self.response(f"owner-{name}", f"{container} {image} tronee-dev-apps {name} False "
                                 f"{self.states[container]}")
        if args[:2] == ["container", "stop"]:
            self.assertEqual(args[2:4], ["--time", "30"])
            self.assertEqual(len(args), 5)
            container = args[-1]
            name = self.containers[container]
            self.assertEqual(container, CONTAINER_IDS[name])
            if f"leave-running-{name}" not in self.fail_at:
                self.states[container] = "exited"
            return self.response(f"stop-{name}")

        self.assertEqual(args[:9], [
            "compose", "-p", "tronee-dev-apps",
            "-f", str(RELEASE.DELIVERY.parent / "app" / "compose.yaml"),
            "-f", str(RELEASE.DELIVERY.parent / "app" / "compose.dev.yaml"),
            "-f", str(self.dev / "apps-tls.yaml"),
        ])
        self.assertEqual([env[f"TRONEE_{service.upper()}_IMAGE"] for service in SERVICES], list(REFS.values()))
        command = args[9:]
        if command == ["config", "--quiet"]:
            return self.response("config")
        if command == ["config", "--no-env-resolution", "--format", "json"]:
            return self.response("model", json.dumps({
                "name": "tronee-dev-apps",
                "networks": {"application": {"internal": True},
                             "data": {"external": True, "name": "tronee-dev_private"}},
                "services": {
                    "api": {"image": REFS["api"], "networks": {"application": None, "data": None},
                            "volumes": [{"type": "bind", "source": str(self.dev / "dev-ca.crt"),
                                         "target": "/run/tronee/dev-ca.crt", "read_only": not self.writable_ca}]},
                    "web": {"image": REFS["web"], "networks": {"application": None}},
                },
            }))
        if command == ["up", "--no-start", "--no-recreate", "--no-build", "--pull", "never", "api", "web"]:
            self.add("api")
            if "up" not in self.fail_at:
                self.add("web")
            if self.late_container:
                self.containers[self.late_container] = "unrelated"
                self.states[self.late_container] = "created"
            return self.response("up")
        self.fail(f"Unexpected command {command}")

    def add(self, name, state="created"):
        container = CONTAINER_IDS[name]
        self.containers[container] = name
        self.states[container] = state

    def response(self, stage, value=""):
        self.events.append(stage)
        if stage == self.interrupt_at:
            self.handlers[signal.SIGTERM](signal.SIGTERM, None)
        if stage in self.fail_at:
            raise subprocess.TimeoutExpired([stage], 1, output=b"secret-fixture-output")
        return subprocess.CompletedProcess([stage], 0, value.encode())

    def rollout(self, environment="development", revision=REVISION):
        output, errors = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(output), contextlib.redirect_stderr(errors):
            code = RELEASE.main([environment, str(self.manifest), revision])
        self.assertNotIn("secret-fixture-output", output.getvalue() + errors.getvalue())
        return code, output.getvalue(), errors.getvalue()

    def assert_no_mutation(self):
        self.assertTrue({"up", "start-api", "start-web", "verify", "stop-api", "stop-web"}.isdisjoint(self.events))

    def test_verified_pair_and_isolated_child_environment(self):
        with patch.dict(os.environ, {
            "DOCKER_HOST": "tcp://foreign.invalid:2375", "DOCKER_CONTEXT": "foreign",
            "COMPOSE_FILE": "other.yaml", "COMPOSE_ENV_FILES": "extra.env", "BASH_ENV": "untrusted",
            "TRONEE_API_IMAGE": "untrusted:tag", "TRONEE_API_ENV_FILE": "untrusted",
        }):
            code, output, errors = self.rollout()
        self.assertEqual(code, 0, errors)
        self.assertIn(f"Development verified {REVISION}", output)
        self.assertEqual(self.events, [
            "manifest", "image-api", "image-web", "network", "config", "model", "inventory",
            "up", "inventory", "owner-api", "owner-web", "start-api", "health-api",
            "start-web", "health-web", "verify", "inventory",
            "state-api", "state-web",
        ])

    def test_refuses_non_dev_and_wrong_manifest_revision(self):
        self.assertEqual(self.rollout(environment="testing")[0], 2)
        self.assertEqual(self.events, [])
        self.assertEqual(self.rollout(revision="9" * 40)[0], 2)
        self.assertEqual(self.events, ["manifest"])

    def test_refuses_bootstrap_lock_contention(self):
        with self.lock.open("xb") as bootstrap:
            fcntl.flock(bootstrap, fcntl.LOCK_EX)
            code, _, errors = self.rollout()
        self.assertEqual(code, 2)
        self.assertIn("lock is held", errors)
        self.assertEqual(self.events, [])

    def test_refuses_missing_or_insecure_tls_configuration(self):
        self.done.unlink()
        self.assertEqual(self.rollout()[0], 2)
        self.done.touch()
        (self.dev / "api.env").unlink()
        (self.dev / "api.env").symlink_to(self.done)
        self.assertEqual(self.rollout()[0], 2)
        self.assertEqual(self.events, [])

    def test_missing_optional_volumes_key_allows_both_images(self):
        self.omit_volumes = True
        code, _, errors = self.rollout()
        self.assertEqual(code, 0, errors)
        self.assertEqual(self.events.count("image-api"), 1)
        self.assertEqual(self.events.count("image-web"), 1)
        self.assertEqual(self.events.count("verify"), 1)

    def test_empty_image_volume_map_is_allowed(self):
        self.image_volumes = {}
        self.assertEqual(self.rollout()[0], 0)

    def test_invalid_volume_shapes_fail_before_creation(self):
        for value in ([], False, "null", 1):
            self.image_volumes = value
            self.assertIn("volume declaration", self.rollout()[2])
            self.assert_no_mutation()

    def test_refuses_wrong_image_digest_revision_volumes_and_missing_image(self):
        self.first_digest = REFS["web"]
        self.assertIn("local image digest", self.rollout()[2])
        self.first_digest = REFS["api"]
        self.image_revision = "9" * 40
        self.assertIn("local image digest", self.rollout()[2])
        self.image_revision = REVISION
        self.image_volumes = {"/data": {}}
        self.assertIn("volume declaration", self.rollout()[2])
        self.image_volumes = None
        self.fail_at = {"image-web"}
        self.assertIn("web local image inspection", self.rollout()[2])
        self.assert_no_mutation()

    def test_refuses_wrong_network_invalid_compose_and_writable_ca(self):
        self.network = "bridge false false isolated"
        self.assertIn("data network", self.rollout()[2])
        self.network = "bridge true false isolated"
        self.fail_at = {"config"}
        self.assertIn("Compose validation", self.rollout()[2])
        self.fail_at.clear()
        self.writable_ca = True
        self.assertIn("read-only", self.rollout()[2])
        self.assert_no_mutation()

    def test_refuses_old_exited_app_and_unknown_inventory(self):
        self.add("web", "exited")
        self.assertIn("Existing Development application", self.rollout()[2])
        self.fail_at = {"inventory"}
        self.assertIn("container inventory", self.rollout()[2])
        self.assert_no_mutation()

    def test_lost_create_response_leaves_partial_pair_unstarted(self):
        self.fail_at = {"up"}
        code, _, errors = self.rollout()
        self.assertEqual(code, 2)
        self.assertIn("partial creation", errors)
        self.assertIn(f"api {CONTAINER_IDS['api']}: created at readback", errors)
        self.assertEqual(self.states, {CONTAINER_IDS["api"]: "created"})
        self.assertEqual(self.events[-3:], ["up", "inventory", "owner-api"])

    def test_unexpected_container_during_creation_blocks_start_and_stop(self):
        self.late_container = "3" * 64
        self.assertEqual(self.rollout()[0], 2)
        self.assertEqual(self.events[-1], "owner-unrelated")
        self.assertTrue({"start-api", "start-web", "stop-api", "stop-web"}.isdisjoint(self.events))

    def test_lost_start_response_stops_exact_pair_without_retry(self):
        self.fail_at = {"start-api"}
        code, _, errors = self.rollout()
        self.assertEqual(code, 2)
        self.assertIn("stopped at readback", errors)
        self.assertEqual(self.events[-5:], ["start-api", "stop-web", "state-web", "stop-api", "state-api"])
        self.assertNotIn("verify", self.events)
        self.assertNotIn("start-web", self.events)
        self.assertEqual(set(self.states.values()), {"exited"})

    def test_interruption_during_start_stops_exact_pair(self):
        self.interrupt_at = "start-api"
        code, _, errors = self.rollout()
        self.assertEqual(code, 1)
        self.assertIn("Interrupted", errors)
        self.assertEqual(self.events[-5:], ["start-api", "stop-web", "state-web", "stop-api", "state-api"])

    def test_waits_for_api_before_starting_web(self):
        self.health["api"].insert(0, "running starting")
        with patch.object(RELEASE, "time", wraps=RELEASE.time) as clock:
            clock.sleep.return_value = None
            self.assertEqual(self.rollout()[0], 0)
        clock.sleep.assert_called_once_with(1)
        self.assertEqual(self.events.count("health-api"), 2)
        self.assertLess(self.events.index("health-api") + 1, self.events.index("start-web"))

    def test_failed_api_health_does_not_start_web(self):
        self.health["api"] = ["running unhealthy"]
        self.assertEqual(self.rollout()[0], 1)
        self.assertNotIn("start-web", self.events)
        self.assertNotIn("verify", self.events)
        self.assertEqual(self.events[-4:], ["stop-web", "state-web", "stop-api", "state-api"])

    def test_health_timeout_stops_the_pair(self):
        self.health["web"] = ["running starting"]
        with patch.object(RELEASE, "time", wraps=RELEASE.time) as clock:
            clock.monotonic.side_effect = [0, 1, 2, 123]
            self.assertEqual(self.rollout()[0], 1)
        self.assertNotIn("verify", self.events)
        self.assertEqual(self.events[-4:], ["stop-web", "state-web", "stop-api", "state-api"])

    def test_lost_web_start_response_never_retries(self):
        self.fail_at = {"start-web"}
        self.assertEqual(self.rollout()[0], 2)
        self.assertEqual(self.events.count("start-web"), 1)
        self.assertNotIn("verify", self.events)
        self.assertEqual(self.events[-4:], ["stop-web", "state-web", "stop-api", "state-api"])

    def test_refuses_wrong_host_or_writable_manifest(self):
        with patch.object(RELEASE.socket, "gethostname", return_value="another-host"):
            self.assertEqual(self.rollout()[0], 2)
        self.manifest.chmod(0o666)
        self.assertEqual(self.rollout()[0], 2)
        self.assertEqual(self.events, [])

    def test_closed_stderr_does_not_prevent_stopping_the_pair(self):
        self.fail_at = {"verify"}
        with patch.object(RELEASE.sys, "stderr") as broken:
            broken.write.side_effect = BrokenPipeError()
            with contextlib.redirect_stdout(io.StringIO()):
                code = RELEASE.main(["development", str(self.manifest), REVISION])
        self.assertEqual(code, 1)
        self.assertEqual(self.events[-4:], ["stop-web", "state-web", "stop-api", "state-api"])

    def test_lost_final_output_stops_the_verified_pair(self):
        class Disconnected(io.StringIO):
            def write(self, text):
                if "Development verified" in text:
                    raise BrokenPipeError()
                return super().write(text)

        with contextlib.redirect_stdout(Disconnected()), contextlib.redirect_stderr(io.StringIO()):
            code = RELEASE.main(["development", str(self.manifest), REVISION])
        self.assertIn("verify", self.events)
        self.assertEqual(code, 1)
        self.assertEqual(self.events[-4:], ["stop-web", "state-web", "stop-api", "state-api"])

    def test_flush_failure_after_verification_stops_both_ids_under_lock(self):
        class BrokenFlush(io.StringIO):
            def flush(self):
                if "Development verified" in self.getvalue():
                    raise OSError("secret-fixture-output")

        errors = io.StringIO()
        with contextlib.redirect_stdout(BrokenFlush()), contextlib.redirect_stderr(errors):
            code = RELEASE.main(["development", str(self.manifest), REVISION])
        self.assertEqual(code, 1)
        self.assertNotIn("secret-fixture-output", errors.getvalue())
        self.assertEqual(self.events[-4:], ["stop-web", "state-web", "stop-api", "state-api"])

    def test_failed_scratch_cleanup_does_not_leave_a_verified_pair_running(self):
        with patch.object(RELEASE.shutil, "rmtree", side_effect=OSError("secret-fixture-output")):
            code, output, errors = self.rollout()
        self.assertIn("verify", self.events)
        self.assertNotIn("Development verified", output)
        self.assertEqual(code, 1, errors)
        self.assertIn("Cleanup failed", errors)
        self.assertTrue(list(self.root.glob("tronee-first-dev-*/release.json")))
        self.assertFalse((self.root / "current").exists())
        self.assertEqual(self.events[-4:], ["stop-web", "state-web", "stop-api", "state-api"])

    def test_cleanup_failure_preserves_preflight_error(self):
        self.network = "bridge false false isolated"
        with patch.object(RELEASE.shutil, "rmtree", side_effect=OSError()):
            code, _, errors = self.rollout()
        self.assertEqual(code, 2)
        self.assertIn("must be isolated", errors)
        self.assertIn("Cleanup failed", errors)
        self.assert_no_mutation()

    def test_cleanup_failure_preserves_stop_and_readback_result(self):
        for uncertain in (False, True):
            self.fail_at = {"verify", "state-web"} if uncertain else {"verify"}
            with patch.object(RELEASE.shutil, "rmtree", side_effect=OSError()):
                code, _, errors = self.rollout()
            self.assertEqual(code, 2 if uncertain else 1, errors)
            self.assertIn("Running release verification", errors)
            self.assertIn("Cleanup failed", errors)
            self.assertEqual("stop unconfirmed" in errors, uncertain)
            self.assertEqual(self.events[-4:], ["stop-web", "state-web", "stop-api", "state-api"])
            self.reset_runtime()

    def reset_runtime(self):
        self.events.clear()
        self.states.clear()
        self.containers.clear()
        self.health = {name: ["running healthy"] for name in SERVICES}

    def test_stdout_absent_at_interpreter_start(self):
        result = REAL_RUN(["/bin/sh", "-c", 'exec /usr/bin/python3 -IB "$@" 1>&-', "shell",
                           RELEASE.__file__, "development", str(self.manifest), REVISION],
                          stderr=subprocess.PIPE, timeout=10)
        self.assertEqual(result.returncode, 2)
        self.assertIn(b"Missing standard output", result.stderr)

    def test_each_output_failure_or_signal_prevents_publication(self):
        for index in range(4):
            for fault in ("write", "flush", "signal"):
                with self.subTest(index=index, fault=fault):
                    handlers = self.handlers

                    class Sink(io.StringIO):
                        count = 0

                        def write(self, text):
                            if fault == "write" and self.count == index:
                                raise BrokenPipeError()
                            return super().write(text)

                        def flush(self):
                            if self.count == index:
                                if fault == "flush":
                                    raise OSError()
                                if fault == "signal":
                                    handlers[signal.SIGHUP](signal.SIGHUP, None)
                            self.count += 1

                    with contextlib.redirect_stdout(Sink()), contextlib.redirect_stderr(io.StringIO()):
                        code = RELEASE.main(["development", str(self.manifest), REVISION])
                    self.assertEqual(code, 1)
                    self.assertFalse((self.root / "current").exists())
                    self.assertEqual(self.events[-4:], ["stop-web", "state-web", "stop-api", "state-api"])
                    self.reset_runtime()

    def test_approval_must_match_and_check_ids_must_be_distinct(self):
        for update in ({"checks": [1] * 5}, {"release": {**self.approval, "revision": "b" * 40}}):
            self.sidecar.write_text(json.dumps({**self.metadata, **update}))
            self.assertEqual(self.rollout()[0], 2)
            self.assert_no_mutation()

    def test_existing_current_or_pending_is_preserved(self):
        for name in ("current", ".first-pending"):
            path = self.root / name
            path.mkdir()
            (path / "old").write_text("preserve")
            self.assertEqual(self.rollout()[0], 2)
            self.assert_no_mutation()
            self.assertEqual((path / "old").read_text(), "preserve")
            path.rename(self.root / ("saved-" + name))

    def test_publication_and_directory_sync_under_bootstrap_lock(self):
        sync = RELEASE.sync_directory
        calls = []

        def observe(path):
            with self.lock.open("rb") as reader, self.assertRaises(BlockingIOError):
                fcntl.flock(reader, fcntl.LOCK_EX | fcntl.LOCK_NB)
            calls.append(path)
            sync(path)

        with patch.object(RELEASE, "sync_directory", observe):
            code, _, errors = self.rollout()
        self.assertEqual(code, 0, errors)
        self.assertEqual(calls, [self.root / ".first-pending", self.root])
        current = self.root / "current"
        self.assertEqual(json.loads((current / "manifest.json").read_text()), self.approval)
        receipt = json.loads((current / "receipt.json").read_text())
        self.assertEqual(receipt["containers"], CONTAINER_IDS)
        self.assertEqual(receipt["observed"], REFS)
        self.assertEqual(receipt["checks"], self.metadata["checks"])
        self.assertEqual(receipt["release"], self.approval)
        self.assertEqual(len(receipt["verified_routes"]), 5)

    def test_receipt_write_failure_retains_pending_and_stops_both(self):
        save = RELEASE.store

        def write(path, data):
            if path.name == "receipt.json":
                raise OSError("secret-fixture-output")
            save(path, data)

        with patch.object(RELEASE, "store", write):
            code, _, errors = self.rollout()
        self.assertEqual(code, 1, errors)
        self.assertIn("publication failed", errors)
        self.assertTrue((self.root / ".first-pending/manifest.json").is_file())
        self.assertFalse((self.root / "current").exists())
        self.assertEqual(self.events[-4:], ["stop-web", "state-web", "stop-api", "state-api"])

    def test_rename_failure_keeps_current_absent(self):
        with patch.object(Path, "rename", side_effect=OSError()):
            code, _, errors = self.rollout()
        self.assertEqual(code, 1, errors)
        self.assertFalse((self.root / "current").exists())
        self.assertEqual(self.events[-4:], ["stop-web", "state-web", "stop-api", "state-api"])

    def test_failed_parent_sync_withdraws_publication_before_stop(self):
        with patch.object(RELEASE, "sync_directory", side_effect=[None, OSError(), None]):
            code, _, errors = self.rollout()
        self.assertEqual(code, 1, errors)
        self.assertFalse((self.root / "current").exists())
        self.assertTrue((self.root / ".first-pending/receipt.json").is_file())
        self.assertEqual(self.events[-4:], ["stop-web", "state-web", "stop-api", "state-api"])

    def test_storage_uncertainty_requires_manual_reconciliation_even_after_stop(self):
        with patch.object(RELEASE, "sync_directory", side_effect=[None, OSError(), OSError()]):
            code, _, errors = self.rollout()
        self.assertEqual(code, 2, errors)
        self.assertIn("storage uncertain", errors)
        self.assertEqual(errors.count("stopped at readback"), 2)

    def test_stalled_console_cannot_block_stop_or_handoff(self):
        # Keep both readers open without draining, even while the child exits.
        program = """
import os, sys
sys.path.insert(0, sys.argv[1])
import test_first_dev as test

def fill(fd):
    os.set_blocking(fd, False)
    try:
        for size in (4096, 1):
            try:
                while True:
                    os.write(fd, b'x' * size)
            except BlockingIOError:
                pass
    finally:
        os.set_blocking(fd, True)

class Stalled(test.FirstDevTest):
    def response(self, stage, value=''):
        if stage == 'verify':
            if sys.argv[2] != 'stderr':
                fill(1)
            if sys.argv[2] != 'stdout':
                fill(2)
            if sys.argv[2] == 'stderr':
                self.fail_at.add('verify')
        return super().response(stage, value)

case = Stalled('test_verified_pair_and_isolated_child_environment')
case.setUp()
try:
    code = test.RELEASE.main(['development', str(case.manifest), test.REVISION])
    case.assertEqual(code, 1)
    case.assertEqual(case.events[-4:], ['stop-web', 'state-web', 'stop-api', 'state-api'])
    case.assertEqual(set(case.states.values()), {'exited'})
    case.assertFalse((case.root / 'current').exists())
    case.assertFalse((case.root / '.first-pending').exists())
    case.assertTrue(os.get_blocking(1) and os.get_blocking(2))
finally:
    case.doCleanups()
"""
        for scenario in ("stdout", "stderr", "both"):
            with self.subTest(scenario=scenario):
                with subprocess.Popen(["/usr/bin/python3", "-IB", "-c", program,
                                       str(Path(__file__).resolve().parent), scenario],
                                      stdout=subprocess.PIPE, stderr=subprocess.PIPE) as child:
                    try:
                        self.assertEqual(child.wait(timeout=8), 0)
                    finally:
                        if child.poll() is None:
                            child.kill()

    def test_late_start_after_stop_readback_remains_uncertain(self):
        original = self.command

        def delayed(argv, **settings):
            if argv[1:3] == ["container", "start"]:
                self.events.append("start-api")
                raise subprocess.TimeoutExpired(argv, 30)
            result = original(argv, **settings)
            if self.events[-1] == "state-api":
                self.states[CONTAINER_IDS["api"]] = "running"
            return result

        with patch.object(RELEASE.subprocess, "run", side_effect=delayed):
            code, _, errors = self.rollout()
        self.assertEqual(code, 2)
        self.assertIn("late start", errors)
        self.assertEqual(self.events.count("start-api"), 1)
        self.assertEqual(self.events[-4:], ["stop-web", "state-web", "stop-api", "state-api"])
        self.assertEqual(self.states[CONTAINER_IDS["api"]], "running")
        self.assertFalse((self.root / "current").exists())

    def test_signal_during_commit_finishes_sync_and_keeps_receipt(self):
        rename = Path.rename

        def interrupt(path, target):
            self.handlers[signal.SIGTERM](signal.SIGTERM, None)
            return rename(path, target)

        with patch.object(Path, "rename", interrupt), patch.object(
                RELEASE, "sync_directory", wraps=RELEASE.sync_directory) as sync:
            code, _, errors = self.rollout()
        self.assertEqual(code, 0, errors)
        self.assertEqual(sync.call_args.args, (self.root,))
        self.assertTrue((self.root / "current/receipt.json").is_file())
        self.assertTrue((self.root / "current/manifest.json").is_file())
        self.assertNotIn("stop-api", self.events)

    def test_verifier_failure_and_lost_stop_response_use_state_readback(self):
        self.fail_at = {"verify", "stop-web"}
        code, output, errors = self.rollout()
        self.assertEqual(code, 1)
        self.assertNotIn("Development verified", output)
        self.assertIn(f"web={CONTAINER_IDS['web']}", output)
        self.assertIn("Running release verification", errors)
        self.assertEqual(errors.count("stopped at readback"), 2)
        self.assertEqual(self.events[-5:], ["verify", "stop-web", "state-web", "stop-api", "state-api"])

    def test_stop_or_readback_failure_still_attempts_both_stops(self):
        self.fail_at = {"verify", "stop-web", "leave-running-web", "state-api"}
        code, _, errors = self.rollout()
        self.assertEqual(code, 2)
        self.assertEqual(errors.count("stop unconfirmed"), 2)
        self.assertEqual(self.events[-4:], ["stop-web", "state-web", "stop-api", "state-api"])


if __name__ == "__main__":
    unittest.main()

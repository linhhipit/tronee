#!/usr/bin/python3 -IB
"""Start the first approved Development API/Web release, using local images.

Run as the DEV administrator from a trusted, reviewed release directory.
Follow docs/runbooks/deployment.md first, including approval of the stop-only
fallback and checks of disk space, data services, schema and image provenance.
This entry point acquires the shared lock itself. Do not wrap it in flock.
Keep the approved manifest in the private release directory (root, 0700).
Alongside it provide root-owned first-approval.json with operator (admin login),
pr (positive number), checks (five distinct positive GitHub job IDs), release
(the approved manifest object). The administrator attests these inputs after
checking them. Use the same directory for all attempts. No other writers.
Only exit 0 plus current/manifest.json and current/receipt.json constitute a
handoff. Console lines are progress only. Rename commits the verified pair.
After interruption or failure reconcile current, .first-pending, any reported
scratch directory, runtime and IDs under the shared lock before further action.
Use an interactive terminal or pipe for stdout. A stalled stdout fails closed.
Stderr is best effort. The last cancellation point is immediately before the
rename. Once commit starts, finish publication and parent sync despite signals.
For exit 2 or a lost start response, a late daemon start is possible even after
a stopped readback. Recheck both IDs and daemon activity under lock, wait for
pending operations to settle and enforce the approved stop-only fallback.
Never retry automatically. Preserve failed staging for administrator inspection.
"""

import fcntl
import io
import json
import os
from pathlib import Path
import re
import shutil
import signal
import socket
import stat
import subprocess
import sys
import tempfile
import time


ROOT_UID = 0
DELIVERY: Path = Path(__file__).resolve().parent
RUN: Path = Path("/run")
LOCK: Path = RUN / "tronee-dev-bootstrap.lock"
TLS_DONE: Path = Path("/etc/tronee-stack/tronee-dev/dev-tls-v1/DONE")
DEV: Path = Path("/etc/tronee-apps/development")
CA_TARGET: str = "/run/tronee/dev-ca.crt"
PROJECT: str = "tronee-dev-apps"
NETWORK: str = "tronee-dev_private"
SERVICES = ("api", "web")
DOCKER: str = "/usr/bin/docker"
PYTHON: str = "/usr/bin/python3"
ID = re.compile(r"[a-f0-9]{64}")
DIGEST = re.compile(r"sha256:[a-f0-9]{64}")


class RolloutError(Exception):
    pass


class UncertainOutcome(RolloutError):
    pass


def require(condition, message):
    if not condition:
        raise RolloutError(message)


def protected_file(metadata):
    return stat.S_ISREG(metadata.st_mode) and metadata.st_uid == ROOT_UID and not metadata.st_mode & 0o022


def write_console(stream, number, line):
    if stream is None or stream.closed:
        raise OSError("Console unavailable")
    if isinstance(stream, io.StringIO):
        print(line, file=stream, flush=True)
        return
    # A private open description leaves the calling shell's flags untouched.
    # Never wait for a reader or leave pending bytes for interpreter shutdown.
    if not (stat.S_ISFIFO(os.fstat(number).st_mode) or os.isatty(number)):
        raise OSError("Expected a terminal or pipe")
    fd = os.open(f"/proc/self/fd/{number}", os.O_WRONLY | os.O_NONBLOCK | os.O_NOCTTY | os.O_CLOEXEC)
    try:
        raw = (line + "\n").encode("ascii")
        if os.write(fd, raw) != len(raw):
            raise OSError("Incomplete console output")
    finally:
        os.close(fd)


def report(message):
    # Diagnostics must never delay stop, readback or lock release.
    try:
        write_console(sys.stderr, 2, message)
    except (OSError, ValueError):
        pass


def emit(line):
    write_console(sys.stdout, 1, line)


def sync_directory(path):
    fd = os.open(path, os.O_DIRECTORY | os.O_RDONLY | os.O_NOFOLLOW)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def store(path, data):
    with path.open("x", encoding="utf-8") as file:
        json.dump(data, file, sort_keys=True)
        file.write("\n")
        file.flush()
        os.fsync(file.fileno())


class FirstRelease:
    """The administrator supplies approval metadata alongside the selected manifest."""

    def __init__(self, directory, release):
        info = directory.lstat()
        require(directory.resolve() == directory and stat.S_ISDIR(info.st_mode)
                and info.st_uid == ROOT_UID and stat.S_IMODE(info.st_mode) == 0o700,
                "Release directory requires private root ownership (0700)")
        self.directory = directory
        self.current = directory / "current"
        self.pending = directory / ".first-pending"
        require(not os.path.lexists(self.current) and not os.path.lexists(self.pending),
                "Existing or unfinished release, reconcile before rollout")
        approval = directory / "first-approval.json"
        require(protected_file(approval.lstat()), "Unsafe first approval file")
        data = json.loads(approval.read_bytes())
        require(isinstance(data, dict) and set(data) == {"operator", "pr", "checks", "release"}
                and isinstance(data["operator"], str) and re.fullmatch(r"[a-z_][a-z0-9_-]{0,63}", data["operator"])
                and type(data["pr"]) is int and data["pr"] > 0
                and isinstance(data["checks"], list) and len(data["checks"]) == 5
                and all(type(n) is int and n > 0 for n in data["checks"])
                and len(set(data["checks"])) == 5 and json.dumps(data["release"], sort_keys=True) == json.dumps(release, sort_keys=True),
                "Invalid first approval or release mismatch")
        self.approval = data

    def commit(self, containers, check_signal):
        # One directory rename publishes both files. Never replace an earlier release.
        try:
            self.pending.mkdir(mode=0o700)
            release = self.approval["release"]
            store(self.pending / "manifest.json", release)
            store(self.pending / "receipt.json", {
                **self.approval, "observed": release["images"], "containers": containers,
                "verified_at_utc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()),
                "verified_routes": ["/", "/health/live", "/health/ready", "/thong-bao", "/_revision"],
            })
            sync_directory(self.pending)
            require(not os.path.lexists(self.current), "Current release appeared during rollout")
            check_signal()
            self.pending.rename(self.current)
            try:
                sync_directory(self.directory)
            except OSError:
                try:
                    self.current.rename(self.pending)
                    sync_directory(self.directory)
                except OSError:
                    raise UncertainOutcome("Release storage uncertain, reconcile current and .first-pending") from None
                raise
        except OSError:
            raise RolloutError("Release publication failed, inspect .first-pending under lock") from None


class FirstDeployment:
    def __init__(self, scratch, revision):
        self.scratch = Path(scratch)
        self.revision = revision
        self.interrupted = False
        self.env = {
            "PATH": "/usr/bin:/bin",
            "LC_ALL": "C",
            "HOME": str(self.scratch),
            "DOCKER_CONFIG": str(self.scratch),
            "DOCKER_HOST": "unix:///var/run/docker.sock",
            "COMPOSE_DISABLE_ENV_FILE": "1",
            "TRONEE_API_ENV_FILE": str(DEV / "api.env"),
        }
        app = DELIVERY.parent / "app"
        self.compose = [
            DOCKER, "compose", "-p", PROJECT,
            "-f", str(app / "compose.yaml"),
            "-f", str(app / "compose.dev.yaml"),
            "-f", str(DEV / "apps-tls.yaml"),
        ]
        self.image_ids = {}

    def interrupt(self, _signum, _frame):
        # Finish the bounded client call before reconciling daemon state.
        self.interrupted = True

    def check_signal(self):
        require(not self.interrupted, "Interrupted")

    def run(self, phase, command, timeout=30):
        try:
            result = subprocess.run(
                command, cwd=DELIVERY.parent.parent, env=self.env,
                stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                check=True, timeout=timeout, start_new_session=True,
            )
            return result.stdout.decode("utf-8").strip()
        except (OSError, subprocess.SubprocessError, UnicodeError):
            raise RolloutError(phase) from None

    def inventory(self):
        ids = self.run("Development container inventory", [
            DOCKER, "container", "ls", "--all", "--no-trunc", "--quiet",
            "--filter", f"label=com.docker.compose.project={PROJECT}",
        ]).splitlines()
        require(all(ID.fullmatch(value) for value in ids), "Invalid container inventory")
        return ids

    def preflight(self, manifest):
        for path in (TLS_DONE, DEV / "api.env", DEV / "apps-tls.yaml", DEV / "dev-ca.crt"):
            try:
                metadata = path.lstat()
            except OSError:
                raise RolloutError("Development TLS setup or configuration is missing") from None
            require(protected_file(metadata), "Development TLS configuration requires root-owned files")
            if path.name == "api.env":
                require(stat.S_IMODE(metadata.st_mode) == 0o600, "Development API file requires mode 0600")

        selected = self.run("Approved manifest and revision validation", [
            PYTHON, "-IB", str(DELIVERY / "release.py"), "select", manifest, self.revision,
        ])
        release = json.loads(selected)
        self.record = FirstRelease(Path(manifest).parent, release)
        images = release["images"]
        snapshot = self.scratch / "release.json"
        snapshot.write_text(selected + "\n", encoding="utf-8")
        for service in SERVICES:
            expected = images[service]
            metadata = self.run(f"{service} local image inspection", [
                DOCKER, "image", "inspect", "--format",
                '{{.Id}}\n{{index .Config.Labels "org.opencontainers.image.revision"}}\n'
                '{{json .RepoDigests}}\n{{json (index .Config "Volumes")}}', expected,
            ]).splitlines()
            require(len(metadata) == 4, f"{service} local image metadata")
            image_id, revision, repo_digests, image_volumes = metadata
            digests = json.loads(repo_digests)
            require(DIGEST.fullmatch(image_id) and revision == self.revision
                    and isinstance(digests, list) and expected in digests
                    and json.loads(image_volumes) in (None, {}),
                    f"{service} local image digest, revision or volume declaration")
            self.image_ids[service] = image_id
            self.env[f"TRONEE_{service.upper()}_IMAGE"] = expected

        network = self.run("Development network inspection", [
            DOCKER, "network", "inspect", "--format",
            '{{.Driver}} {{.Internal}} {{.EnableIPv6}} '
            '{{index .Options "com.docker.network.bridge.gateway_mode_ipv4"}}', NETWORK,
        ])
        require(network == "bridge true false isolated", "Development data network must be isolated")
        self.run("Development Compose validation", [*self.compose, "config", "--quiet"])
        self.check_compose_model(images)
        require(not self.inventory(), "Existing Development application containers found")
        self.check_signal()
        return snapshot

    def check_compose_model(self, images):
        # Skip service env-file resolution and keep the model out of operator output.
        model = json.loads(self.run("Development Compose model", [
            *self.compose, "config", "--no-env-resolution", "--format", "json",
        ]))
        services, networks = model["services"], model["networks"]
        require(model["name"] == PROJECT and set(services) == set(SERVICES)
                and set(networks) == {"application", "data"} and not model.get("volumes")
                and networks["application"].get("internal") is True
                and networks["data"].get("external") is True and networks["data"]["name"] == NETWORK,
                "Unexpected Development Compose project, services, networks or volumes")
        for name, service in services.items():
            expected_networks = {"application", "data"} if name == "api" else {"application"}
            require(service["image"] == images[name] and set(service["networks"]) == expected_networks
                    and not any(service.get(key) for key in ("ports", "volumes_from", "network_mode")),
                    f"Unexpected {name} Compose image, networking or volume inheritance")
        mounts = services["api"].get("volumes", [])
        require(len(mounts) == 1 and not services["web"].get("volumes"), "Unexpected application mounts")
        ca = mounts[0]
        require(ca["type"] == "bind" and ca["source"] == str(DEV / "dev-ca.crt")
                and ca["target"] == CA_TARGET and ca.get("read_only") is True,
                "API requires the approved read-only Development CA bind mount")

    def created_containers(self):
        created = {}
        for container in self.inventory():
            labels = self.run("Development container ownership inspection", [
                DOCKER, "container", "inspect", "--format",
                '{{.Id}} {{.Image}} {{index .Config.Labels "com.docker.compose.project"}} '
                '{{index .Config.Labels "com.docker.compose.service"}} '
                '{{index .Config.Labels "com.docker.compose.oneoff"}} {{.State.Status}}', container,
            ]).split()
            require(len(labels) == 6, "Incomplete Development container metadata")
            actual_id, image, project, service, oneoff, state = labels
            require(actual_id == container and project == PROJECT and service in SERVICES
                    and oneoff.lower() == "false" and image == self.image_ids[service]
                    and state == "created" and service not in created,
                    "Unexpected container after create-only up")
            created[service] = container
        return created

    def state(self, container):
        return self.run("Container state inspection", [
            DOCKER, "container", "inspect", "--format", "{{.State.Status}}", container,
        ])

    def start_and_wait(self, service, container):
        # Compose start on the DEV host has no --wait. Start only the recorded ID.
        self.check_signal()
        try:
            self.run(f"{service} start", [DOCKER, "container", "start", container])
        except RolloutError:
            raise UncertainOutcome(f"{service} late start possible, reconcile daemon and IDs") from None
        deadline = time.monotonic() + 120
        while True:
            self.check_signal()
            status = self.run(f"{service} health inspection", [
                DOCKER, "container", "inspect", "--format",
                "{{.State.Status}} {{if .State.Health}}{{.State.Health.Status}}{{end}}", container,
            ], 10)
            self.check_signal()
            require(time.monotonic() < deadline, f"{service} health timeout")
            if status == "running healthy":
                return
            require(status == "running starting", f"{service} failed its health check")
            time.sleep(1)

    def stop(self, created):
        complete = True
        for service in reversed(SERVICES):
            container = created[service]
            try:
                self.run("Stop request", [DOCKER, "container", "stop", "--time", "30", container], 45)
            except RolloutError:
                # The daemon can commit a stop after the client loses the response.
                pass
            try:
                stopped = self.state(container) in {"created", "exited"}
            except RolloutError:
                stopped = False
            complete = complete and stopped
            report(f"{service} {container}: {'stopped at readback' if stopped else 'stop unconfirmed'}")
        return complete

    def deploy(self, snapshot, finish_staging):
        self.check_signal()
        created = None
        try:
            # Separate create and start so the stop targets are known before anything runs.
            self.run("Create-only up", [
                *self.compose, "up", "--no-start", "--no-recreate", "--no-build", "--pull", "never", *SERVICES,
            ], 120)
            observed = self.created_containers()
            require(set(observed) == set(SERVICES), "Create-only up did not produce the complete pair")
            created = observed
            self.check_signal()
            emit(f"Created Development containers api={created['api']} web={created['web']}")
            for service in SERVICES:
                self.start_and_wait(service, created[service])
            self.check_signal()
            self.run("Running release verification", [
                "/usr/bin/bash", str(DELIVERY / "verify-running.sh"), str(snapshot), self.revision,
            ], 120)
            require(set(self.inventory()) == set(created.values())
                    and all(self.state(container) == "running" for container in created.values()),
                    "Verified container identities or states changed")
            self.check_signal()
            # Keep the stop-only fallback armed until cleanup and the final receipt succeed.
            require(finish_staging(), "Staging cleanup failed")
            self.check_signal()
            for service in SERVICES:
                self.check_signal()
                emit(f"{service} {created[service]} {self.env[f'TRONEE_{service.upper()}_IMAGE']}")
            self.check_signal()
            emit(f"Development verified {self.revision} (publication pending)")
            self.check_signal()
            self.record.commit(created, self.check_signal)
            return 0
        except (RolloutError, OSError, ValueError) as error:
            reason = str(error) if isinstance(error, RolloutError) else "Local I/O failure"
            report(f"STOP: {reason}.")
            if created is None:
                try:
                    for service, container in self.created_containers().items():
                        report(f"{service} {container}: created at readback")
                except RolloutError:
                    report("Create readback unconfirmed.")
                report("Start was not requested. Reconcile possible partial creation under the Development lock.")
                return 2
            complete = self.stop(created)
            report("Reconcile daemon state under the Development lock before any retry.")
            return 1 if complete and not isinstance(error, UncertainOutcome) else 2


def main(args):
    if len(args) != 3 or args[0] != "development" or not re.fullmatch(r"[a-f0-9]{40}", args[2]):
        report("Usage: /usr/bin/python3 -IB infra/delivery/first-dev.py development APPROVED_MANIFEST FULL_SHA")
        return 2
    if sys.stdout is None or sys.stdout.closed or not sys.stdout.writable():
        report("STOP: Missing standard output.")
        return 2
    if os.geteuid() != 0:
        report("STOP: Development administrator privileges are required.")
        return 2
    try:
        if sys.stdout is sys.__stdout__:
            require(stat.S_ISFIFO(os.fstat(1).st_mode) or os.isatty(1), "Expected stdout terminal or pipe")
        require(socket.gethostname().split(".")[0] == "tronee-dev", "Wrong Development host")
        manifest = Path(args[1]).absolute()
        require(protected_file(manifest.lstat()), "Approved manifest requires a protected root-owned file")
        fd = os.open(LOCK, os.O_CREAT | os.O_NOFOLLOW | os.O_RDONLY | os.O_CLOEXEC, 0o600)
        with os.fdopen(fd, "rb") as lock:
            require(protected_file(os.fstat(lock.fileno())), "Unsafe Development bootstrap lock")
            try:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                raise RolloutError("Development bootstrap lock is held") from None
            scratch = tempfile.mkdtemp(prefix="tronee-first-dev-", dir=RUN)
            attempted = False

            def cleanup():
                nonlocal attempted
                attempted = True
                try:
                    shutil.rmtree(scratch)
                    return True
                except OSError:
                    report(f"Cleanup failed, inspect {scratch} under lock.")
                    return False

            try:
                rollout = FirstDeployment(scratch, args[2])
                signal.signal(signal.SIGINT, rollout.interrupt)
                signal.signal(signal.SIGTERM, rollout.interrupt)
                signal.signal(signal.SIGHUP, rollout.interrupt)
                return rollout.deploy(rollout.preflight(str(manifest)), cleanup)
            finally:
                if not attempted:
                    cleanup()
    except RolloutError as error:
        report(f"STOP: {error}.")
    except (OSError, ValueError, KeyError, TypeError, AttributeError):
        report("STOP: Development rollout could not read or validate required metadata.")
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))

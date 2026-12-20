#!/usr/bin/python3 -IB
"""Start the first approved Development API/Web release, using local images.

Run as the DEV administrator from a trusted, reviewed release directory.
Follow docs/runbooks/deployment.md first, including approval of the stop-only
fallback and checks of disk space, data services, schema and image provenance.
This entry point acquires the shared lock itself. Do not wrap it in flock.
After any failure reconcile the reported IDs before another rollout.
"""

from contextlib import ExitStack
import fcntl
import json
import os
from pathlib import Path
import re
import signal
import socket
import stat
import subprocess
import sys
import tempfile
import time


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


def require(condition, message):
    if not condition:
        raise RolloutError(message)


def protected_file(metadata):
    return stat.S_ISREG(metadata.st_mode) and metadata.st_uid == 0 and not metadata.st_mode & 0o022


def report(message):
    # A closed SSH stream must not interrupt the stop-only fallback.
    try:
        print(message, file=sys.stderr, flush=True)
    except (OSError, ValueError):
        pass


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
        images = json.loads(selected)["images"]
        snapshot = self.scratch / "release.json"
        snapshot.write_text(selected + "\n", encoding="utf-8")
        for service in SERVICES:
            expected = images[service]
            metadata = self.run(f"{service} local image inspection", [
                DOCKER, "image", "inspect", "--format",
                '{{.Id}}\n{{index .Config.Labels "org.opencontainers.image.revision"}}\n'
                '{{json .RepoDigests}}\n{{json .Config.Volumes}}', expected,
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
        self.run(f"{service} start", [DOCKER, "container", "start", container])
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
            print(f"Created Development containers api={created['api']} web={created['web']}", flush=True)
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
            finish_staging()
            self.check_signal()
            for service in SERVICES:
                print(service, created[service], self.env[f"TRONEE_{service.upper()}_IMAGE"], flush=True)
            self.check_signal()
            print(f"Development verified {self.revision}", flush=True)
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
            return 1 if complete else 2


def main(args):
    if len(args) != 3 or args[0] != "development" or not re.fullmatch(r"[a-f0-9]{40}", args[2]):
        report("Usage: /usr/bin/python3 -IB infra/delivery/first-dev.py development APPROVED_MANIFEST FULL_SHA")
        return 2
    if os.geteuid() != 0:
        report("STOP: Development administrator privileges are required.")
        return 2
    try:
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
            with ExitStack() as staging:
                scratch = staging.enter_context(tempfile.TemporaryDirectory(prefix="tronee-first-dev-", dir=RUN))
                rollout = FirstDeployment(scratch, args[2])
                signal.signal(signal.SIGINT, rollout.interrupt)
                signal.signal(signal.SIGTERM, rollout.interrupt)
                signal.signal(signal.SIGHUP, rollout.interrupt)
                return rollout.deploy(rollout.preflight(str(manifest)), staging.close)
    except RolloutError as error:
        report(f"STOP: {error}.")
    except (OSError, ValueError, KeyError, TypeError, AttributeError):
        report("STOP: Development rollout could not read or validate required metadata.")
    return 2


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))

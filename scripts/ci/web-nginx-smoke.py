"""Run the Web image and a deterministic API upstream on a private CI network."""

import argparse
from dataclasses import dataclass
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time
import uuid


asset_links_path = "/.well-known/assetlinks.json"
dev_host = "app-links-dev.tronee.test"
SPA_PATHS = ("/thong-bao", "/apiary", "/hop-dong/00000000-0000-4000-8000-000000000001")
health_responses = {"/health/live": {"status": "live"}, "/health/ready": {"status": "ready"}}
unknown_health_path = "/health/other"
api_requests = (
    ("POST", "/api/auth/refresh"),
    ("GET", "/api/notifications?workspace=tenant&limit=20"),
    ("GET", "/api/notifications/00000000-0000-4000-8000-000000000001/resolve"),
    ("GET", "/api/properties?offset=0"),
    ("POST", "/api/properties"),
    ("GET", "/api/public/properties/00000000-0000-4000-8000-000000000001"),
    ("GET", "/api/admin/property-applications?offset=0"),
    ("GET", "/api/unknown"),
    ("GET", "/api"),
)
client_forwarded_headers = (
    ("Forwarded", "for=203.0.113.23"),
    ("X-Forwarded-For", "203.0.113.23, 203.0.113.24"),
    ("X-Forwarded-Host", "fixture.example.invalid"),
    ("X-Forwarded-Proto", "https"),
)
DAL = [{
    "relation": ["delegate_permission/common.handle_all_urls"],
    "target": {
        "namespace": "android_app",
        "package_name": "vn.tronee.development",
        "sha256_cert_fingerprints": [":".join(["AB"] * 32)],
    },
}]


@dataclass(frozen=True)
class Response:
    status: int
    content_type: str
    body: bytes


def run(*args, timeout=30, **kwargs):
    return subprocess.run(args, check=True, timeout=timeout, **kwargs)


def parse_wget(result):
    headers = result.stderr.decode(errors="replace")
    status_codes = re.findall(r"(?m)^[ \t]*HTTP/1\.[01]\s+(\d{3})\b", headers)
    if not status_codes:
        status_codes = re.findall(
            r"(?m)^wget: server returned error: HTTP/1\.[01]\s+(\d{3})\b", headers,
        )
    if len(status_codes) != 1:
        raise AssertionError(f"Expected one HTTP response and no redirect: {headers.strip()}")
    status = int(status_codes[0])
    if (result.returncode == 0) != (status < 400):
        raise AssertionError(f"wget exit {result.returncode} for HTTP {status}")
    content_type = re.search(r"(?im)^\s*Content-Type:\s*([^;\r\n]+)", headers)
    return Response(status, content_type[1].strip().lower() if content_type else "", result.stdout)


def request(container, path, host=dev_host, *, server="127.0.0.1", headers=(), method="GET"):
    options = ["--header", f"Host: {host}"]
    for name, value in headers:
        options += ["--header", f"{name}: {value}"]
    if method == "POST":
        options += ["--post-data", ""]
    result = subprocess.run(
        [
            "docker", "exec", container, "wget", "-S", "-T", "2", "-O", "-",
            *options, f"http://{server}:8080{path}",
        ],
        capture_output=True,
        timeout=10,
    )
    return parse_wget(result)


def wait_for_http(container, path="/"):
    for _ in range(24):
        try:
            if request(container, path).status == 200:
                return
        except AssertionError:
            pass
        time.sleep(0.5)
    raise RuntimeError(f"Nginx failed to serve {path} in {container}")


def bind(source, destination):
    return ["--mount", f"type=bind,src={source},dst={destination},readonly"]


def compose_web_mounts(image, directory, override):
    files = ["-f", "infra/app/compose.yaml", "-f", "infra/app/compose.dev.yaml"]
    if override:
        files += ["-f", "infra/app/compose.dev-app-links.yaml"]
    environment = {
        **os.environ,
        "TRONEE_WEB_IMAGE": image,
        "TRONEE_API_IMAGE": image,
        "TRONEE_API_ENV_FILE": str(directory / "api.env"),
        "TRONEE_DEV_APP_LINKS_DIR": str(directory / "association"),
    }
    result = run("docker", "compose", *files, "config", "--format", "json",
                 env=environment, capture_output=True)
    return json.loads(result.stdout)["services"]["web"].get("volumes", [])


def write_fixture(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)
    path.chmod(0o644)


def stub_configuration():
    routes = [
        f"location = {path} {{ return 200 '{json.dumps(body)}'; }}"
        for path, body in health_responses.items()
    ]
    echo = json.dumps({
        "method": "$request_method",
        "uri": "$request_uri",
        "forwarded": "$http_forwarded",
        "for": "$http_x_forwarded_for",
        "host": "$http_x_forwarded_host",
        "proto": "$http_x_forwarded_proto",
    })
    routes.append(f"location ~ ^/api(?:/|$) {{ return 200 '{echo}'; }}")
    return (
        "pid /tmp/nginx.pid; events {} http {\n"
        "client_body_temp_path /tmp/client; proxy_temp_path /tmp/proxy;\n"
        "fastcgi_temp_path /tmp/fastcgi; uwsgi_temp_path /tmp/uwsgi; scgi_temp_path /tmp/scgi;\n"
        "server { listen 8080; default_type application/json;\n"
        + "\n".join(routes)
        + "\nlocation / { return 404; } } }\n"
    ).encode()


class Smoke:
    def __init__(self, name):
        self.name = name
        self.image = f"{name}:local"
        self.containers = []
        self.passed = 0
        self.failed = 0
        self.runtime = [
            "--network", name,
            "--read-only", "--tmpfs", "/tmp:rw,nosuid,nodev,noexec,size=64m",
            "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
        ]

    def verify(self, label, check):
        try:
            value = check()
        except (AssertionError, ValueError, subprocess.SubprocessError) as error:
            self.failed += 1
            print(f"FAIL {label}: {error}", flush=True)
            raise
        self.passed += 1
        print(f"PASS {label}", flush=True)
        return value

    def start(self, suffix, mounts, alias=None):
        name = f"{self.name}-{suffix}"
        options = self.runtime + mounts
        if alias:
            options += ["--network-alias", alias]
        self.verify(f"{suffix} nginx -t", lambda: run(
            "docker", "run", "--rm", *options, self.image, "-t",
        ))
        self.containers.append(name)
        run("docker", "run", "--detach", "--name", name, *options, self.image,
            stdout=subprocess.DEVNULL)
        return name

    def close(self):
        if self.containers:
            subprocess.run(["docker", "rm", "-f", *self.containers],
                           check=False, timeout=30, stdout=subprocess.DEVNULL)
        subprocess.run(["docker", "network", "rm", self.name],
                       check=False, timeout=30, capture_output=True)


def expect(response, status, content_type=None, body=None):
    if response.status != status:
        raise AssertionError(f"expected HTTP {status}, got {response.status}")
    if content_type is not None and response.content_type != content_type:
        raise AssertionError(f"expected {content_type}, got {response.content_type}")
    if body is not None and response.body != body:
        raise AssertionError("response body differs")
    return response


def collect_base(smoke, container):
    found = {}
    found["/"] = smoke.verify("base root", lambda: expect(request(container, "/"), 200, "text/html"))
    if not found["/"].body:
        raise AssertionError("base index.html is empty")
    for path in (*SPA_PATHS, asset_links_path):
        found[path] = smoke.verify(
            f"base SPA {path}",
            lambda: expect(request(container, path), 200, "text/html", found["/"].body),
        )
    for path, body in health_responses.items():
        found[path] = smoke.verify(
            f"base health upstream {path}",
            lambda: expect(request(container, path), 200, "application/json", json.dumps(body).encode()),
        )
    found[unknown_health_path] = smoke.verify(
        f"base rejects {unknown_health_path}", lambda: expect(request(container, unknown_health_path), 404),
    )
    return found


def compare_with_base(smoke, label, container, baseline, skip=()):
    for path, original in baseline.items():
        if path not in skip:
            smoke.verify(
                f"{label} matches base {path}",
                lambda: expect(request(container, path), original.status,
                               original.content_type, original.body),
            )


def check_api_forwarding(smoke, client, web):
    response = run("docker", "inspect", "--format", "{{json .NetworkSettings.Networks}}",
                   client, capture_output=True)
    client_ip = json.loads(response.stdout)[smoke.name]["IPAddress"]
    if not client_ip or client_ip.startswith("127."):
        raise AssertionError("API smoke client needs its internal bridge address")
    for method, path in api_requests:
        def check():
            result = expect(request(client, path, server=web, headers=client_forwarded_headers,
                                    method=method), 200, "application/json")
            upstream = json.loads(result.body)
            if upstream != {
                "method": method, "uri": path, "forwarded": "", "for": client_ip,
                "host": "", "proto": "http",
            }:
                raise AssertionError("upstream route, method, or forwarded header differs")

        smoke.verify(f"{web} API forwarding {method} {path}", check)


def run_smoke(smoke, directory, head, base):
    baseline_conf = directory / "base-nginx.conf"
    original = run("git", "show", f"{base}:infra/app/nginx.conf", capture_output=True)
    write_fixture(baseline_conf, original.stdout)
    stub_conf = directory / "stub-nginx.conf"
    write_fixture(stub_conf, stub_configuration())
    write_fixture(directory / "api.env", b"")
    write_fixture(directory / "association" / "hosts" / "dev.conf", f"{dev_host} 1;\n".encode())
    asset = directory / "association" / "web" / asset_links_path.lstrip("/")
    dal_body = (json.dumps(DAL, indent=2) + "\n").encode()
    write_fixture(asset, dal_body)

    run("docker", "build", "--file", "infra/app/web.Dockerfile",
        "--build-arg", f"REVISION={head}", "--tag", smoke.image, ".", timeout=540)
    run("docker", "image", "inspect", "--format", "{{.Id}}", smoke.image)
    run("docker", "network", "create", "--internal", smoke.name, stdout=subprocess.DEVNULL)

    if compose_web_mounts(smoke.image, directory, override=False):
        raise AssertionError("DEV without the overlay has unexpected Web mounts")
    overlay = compose_web_mounts(smoke.image, directory, override=True)
    overlay_mounts = []
    for volume in overlay:
        if volume["type"] != "bind" or not volume.get("read_only"):
            raise AssertionError("Expected read-only bind mounts from the DEV overlay")
        overlay_mounts += bind(volume["source"], volume["target"])
    if len(overlay) != 3:
        raise AssertionError("Expected three Web mounts from the DEV overlay")

    stub = smoke.start("stub", bind(stub_conf, "/etc/nginx/nginx.conf"), alias="api")
    wait_for_http(stub, "/health/live")
    baseline_web = smoke.start("base", bind(baseline_conf, "/etc/nginx/nginx.conf"))
    wait_for_http(baseline_web)
    baseline = collect_base(smoke, baseline_web)
    plain_web = smoke.start("plain", [])
    wait_for_http(plain_web)
    compare_with_base(smoke, "no overlay", plain_web, baseline)
    check_api_forwarding(smoke, stub, plain_web)
    overlay_web = smoke.start("overlay", overlay_mounts)
    wait_for_http(overlay_web)
    compare_with_base(smoke, "overlay", overlay_web, baseline, skip=(asset_links_path,))
    check_api_forwarding(smoke, stub, overlay_web)
    smoke.verify("overlay serves exact DAL JSON for allowed Host",
                 lambda: expect(request(overlay_web, asset_links_path), 200, "application/json", dal_body))
    smoke.verify("overlay returns 404 for another Host",
                 lambda: expect(request(overlay_web, asset_links_path, "other.tronee.test"), 404))
    asset.unlink()
    smoke.verify("overlay returns 404 when the DAL file is missing",
                 lambda: expect(request(overlay_web, asset_links_path), 404))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("tested_sha")
    parser.add_argument("base")
    args = parser.parse_args()
    for sha in (args.tested_sha, args.base):
        if not re.fullmatch(r"[a-f0-9]{40}", sha):
            parser.error("expected full Git commit IDs")
    checked_out = run("git", "rev-parse", "--verify", "HEAD", capture_output=True, text=True)
    if checked_out.stdout.strip() != args.tested_sha:
        parser.error("checkout does not match the tested commit")
    print(f"Web Nginx smoke tested_sha={args.tested_sha} base_config={args.base}", flush=True)

    smoke = Smoke(f"tronee-web-smoke-{uuid.uuid4().hex[:12]}")
    with tempfile.TemporaryDirectory(prefix="tronee-web-smoke-") as directory:
        try:
            run_smoke(smoke, Path(directory), args.tested_sha, args.base)
        except (AssertionError, OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
            if smoke.failed == 0:
                smoke.failed += 1
                print(f"FAIL setup: {error}", flush=True)
            return 1
        finally:
            smoke.close()
            print(f"Web Nginx smoke: {smoke.passed} passed, {smoke.failed} failed", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

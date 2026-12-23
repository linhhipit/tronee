"""Run the Web image and a deterministic API upstream on a private CI network."""

import argparse
from dataclasses import dataclass
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import threading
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
    ("CF-Connecting-IP", "198.51.100.77"),
)
upload_smoke_path = "/api/files/uploads/smoke-fixture"
one_mb_plus_one = 1024 * 1024 + 1
two_mb = 2 * 1024 * 1024
ten_mb = 10 * 1024 * 1024
eleven_mb_plus_one = 11 * 1024 * 1024 + 1
r2_smoke_host = "0123456789abcdef0123456789abcdef.r2.cloudflarestorage.com"
r2_forbidden_sni = "forbidden.example.invalid"
mail_host = "mail-dev.example.invalid"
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


def parse_raw_http(raw):
    if not raw or b"\r\n\r\n" not in raw:
        raise AssertionError("Expected a complete HTTP/1.x response")
    head_bytes, body = raw.split(b"\r\n\r\n", 1)
    head = head_bytes.decode("iso-8859-1", errors="replace")
    lines = head.split("\r\n")
    status_match = re.match(r"^HTTP/1\.[01]\s+(\d{3})\b", lines[0])
    if not status_match:
        raise AssertionError(f"Invalid HTTP status line: {lines[0]!r}")
    status = int(status_match.group(1))
    content_type = ""
    chunked = False
    for line in lines[1:]:
        if ":" not in line:
            continue
        name, value = line.split(":", 1)
        lowered = name.strip().lower()
        if lowered == "content-type":
            content_type = value.split(";", 1)[0].strip().lower()
        elif lowered == "transfer-encoding" and "chunked" in value.lower():
            chunked = True
    if chunked:
        decoded = bytearray()
        cursor = 0
        while True:
            end = body.find(b"\r\n", cursor)
            if end == -1:
                raise AssertionError("Malformed chunked HTTP body")
            size_token = body[cursor:end].split(b";", 1)[0].strip()
            size = int(size_token, 16)
            cursor = end + 2
            if size == 0:
                break
            decoded.extend(body[cursor:cursor + size])
            cursor += size + 2
        body = bytes(decoded)
    return Response(status, content_type, body)


def http_response_complete(raw):
    """Tell whether raw holds one whole response, so a caller need not wait for EOF."""
    head, separator, body = raw.partition(b"\r\n\r\n")
    if not separator:
        return False
    head = head.lower()
    if re.search(rb"\r\ntransfer-encoding:[^\r]*chunked", head):
        return body.endswith(b"0\r\n\r\n")
    length = re.search(rb"\r\ncontent-length:[ \t]*(\d+)", head)
    return length is not None and len(body) >= int(length.group(1))


def tls_client_hello(server_name):
    """Build a minimal RFC 5246 TLS 1.2 ClientHello record carrying the given SNI."""
    host = server_name.encode("ascii")
    sni_entry = b"\x00" + len(host).to_bytes(2, "big") + host
    sni_list = len(sni_entry).to_bytes(2, "big") + sni_entry
    sni_ext = b"\x00\x00" + len(sni_list).to_bytes(2, "big") + sni_list
    extensions = len(sni_ext).to_bytes(2, "big") + sni_ext
    body = (
        b"\x03\x03"
        + (b"\x00" * 32)
        + b"\x00"
        + b"\x00\x02\x00\x9c"
        + b"\x01\x00"
        + extensions
    )
    handshake = b"\x01" + len(body).to_bytes(3, "big") + body
    return b"\x16\x03\x01" + len(handshake).to_bytes(2, "big") + handshake


def send_raw_tcp(container, server, port, payload, *, timeout=30, command=None, half_close=False):
    """Send raw bytes over nc and return what the server answers.

    `docker exec -i` can stay attached after nc exits for as long as its stdin is open, so
    EOF alone cannot end an exchange that keeps stdin open. By default stdin stays open and
    reading stops at a whole HTTP response. With half_close, stdin closes after the payload
    and reading stops only when the server closes the socket.
    """
    cmd = command or ["docker", "exec", "-i", container, "nc", server, str(port)]
    proc = subprocess.Popen(
        cmd,
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    timed_out = threading.Event()

    def on_timeout():
        timed_out.set()
        proc.kill()

    timer = threading.Timer(timeout, on_timeout)
    timer.start()

    def feed():
        try:
            view = memoryview(payload)
            chunk_size = 65536
            for offset in range(0, len(view), chunk_size):
                if timed_out.is_set() or proc.poll() is not None:
                    break
                proc.stdin.write(view[offset:offset + chunk_size])
            if not timed_out.is_set() and proc.poll() is None:
                proc.stdin.flush()
            # An HTTP exchange keeps stdin open: BusyBox nc would otherwise half-close
            # the socket early and Nginx could log HTTP 499 instead of answering.
            if half_close:
                proc.stdin.close()
        except (BrokenPipeError, OSError, ValueError):
            pass

    writer = threading.Thread(target=feed, daemon=True)
    writer.start()
    received = bytearray()
    try:
        while chunk := proc.stdout.read1(65536):
            received += chunk
            if not half_close and http_response_complete(bytes(received)):
                proc.kill()
                break
        stderr = proc.stderr.read()
    finally:
        timer.cancel()
        for stream in (proc.stdin, proc.stdout, proc.stderr):
            try:
                stream.close()
            except OSError:
                pass
        writer.join(timeout=2)
        try:
            proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait(timeout=5)
    if timed_out.is_set():
        raise TimeoutError(
            f"TCP exchange to {server}:{port} timed out after {timeout}s "
            f"with {len(received)} bytes received: {bytes(received[:80])!r}"
        )
    return bytes(received), stderr


def post_sized(container, path, byte_count, *, server="127.0.0.1", host=dev_host, headers=()):
    header_lines = [
        f"POST {path} HTTP/1.1",
        f"Host: {host}",
        f"Content-Length: {byte_count}",
        "Content-Type: application/octet-stream",
        "Connection: close",
        *(f"{name}: {value}" for name, value in headers),
    ]
    payload = ("\r\n".join(header_lines) + "\r\n\r\n").encode("ascii") + (b"0" * byte_count)
    stdout, _ = send_raw_tcp(container, server, 8080, payload, timeout=30)
    return parse_raw_http(stdout)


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


def wait_for_tcp(container, port):
    for _ in range(24):
        result = subprocess.run(
            ["docker", "exec", container, "nc", "-z", "127.0.0.1", str(port)],
            capture_output=True,
            timeout=5,
        )
        if result.returncode == 0:
            return
        time.sleep(0.5)
    raise RuntimeError(f"TCP port {port} did not open in {container}")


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


def compose_cloudflare_web_config(image, directory):
    files = [
        "-f", "infra/app/compose.yaml",
        "-f", "infra/app/compose.dev.yaml",
        "-f", "infra/app/compose.dev-cloudflare.yaml",
    ]
    environment = {
        **os.environ,
        "TRONEE_WEB_IMAGE": image,
        "TRONEE_API_IMAGE": image,
        "TRONEE_API_ENV_FILE": str(directory / "api.env"),
        "TRONEE_DEV_APP_SUBNET": "172.30.20.0/28",
        "TRONEE_DEV_WEB_IP": "172.30.20.10",
        "TRONEE_DEV_CLOUDFLARE_INGRESS_SUBNET": "172.30.21.0/28",
        "TRONEE_DEV_CLOUDFLARED_IP": "172.30.21.10",
        "TRONEE_R2_ENDPOINT_HOST": r2_smoke_host,
        "TRONEE_DEV_R2_API_SUBNET": "172.30.25.0/28",
        "TRONEE_DEV_R2_EGRESS_SUBNET": "172.30.23.0/28",
        "TRONEE_DEV_KEYRING_DIR": str(directory / "keyring"),
        "TRONEE_DEV_INGRESS_CONFIG_DIR": str(directory / "trusted-ingress"),
        "TRONEE_DEV_R2_EGRESS_ALLOWLIST_FILE": str(directory / "r2-allowlist.conf"),
    }
    result = run("docker", "compose", *files, "config", "--format", "json",
                 env=environment, capture_output=True)
    web = json.loads(result.stdout)["services"]["web"]
    volumes = web.get("volumes", [])
    if len(volumes) != 2:
        raise AssertionError("Expected two read-only Web mounts from compose.dev-cloudflare.yaml")
    targets = set()
    for volume in volumes:
        if volume.get("type") != "bind" or not volume.get("read_only"):
            raise AssertionError("Expected read-only bind mounts from compose.dev-cloudflare.yaml")
        targets.add(volume.get("target"))
    if targets != {
        "/run/tronee/dev-ingress/nginx/trusted-ingress",
        "/run/tronee/dev-ingress/nginx/upload-temp/client-temp.conf",
    }:
        raise AssertionError(f"Unexpected DEV Cloudflare Web mount targets: {sorted(targets)}")
    tmpfs_entries = web.get("tmpfs", [])
    mount_points = [str(entry).split(":", 1)[0] for entry in tmpfs_entries]
    if len(mount_points) != len(set(mount_points)):
        raise AssertionError("Duplicate Web tmpfs mount points in compose.dev-cloudflare.yaml")
    upload_tmpfs = [str(entry) for entry in tmpfs_entries if str(entry).startswith("/var/cache/nginx:")]
    size_match = re.search(r"(?:^|,)size=(\d+)m(?:,|$)", upload_tmpfs[0]) if upload_tmpfs else None
    if not size_match or int(size_match.group(1)) < 128:
        raise AssertionError("Expected >= 128m /var/cache/nginx tmpfs for concurrent uploads")
    return web


def check_tunnel_compose(directory):
    """Let Compose itself parse the separate tunnel project, with and without the mail viewer."""
    environment = {
        **os.environ,
        "TRONEE_DEV_CLOUDFLARED_IP": "172.30.21.10",
        "TRONEE_DEV_MAIL_INGRESS_SUBNET": "172.30.22.0/28",
        "TRONEE_DEV_TUNNEL_EGRESS_SUBNET": "172.30.24.0/28",
        "TRONEE_CLOUDFLARED_TOKEN_FILE": str(directory / "cf.token"),
    }
    tunnel = ["-f", "infra/app/compose.dev-tunnel.yaml"]
    ingress = {"cloudflare_ingress", "cloudflare_egress"}
    for files, expected in (
        (tunnel, {"cloudflared": ingress}),
        (
            [*tunnel, "-f", "infra/app/compose.dev-mail-viewer.yaml"],
            {"cloudflared": ingress | {"mail_ingress"}, "mail-viewer": {"mail_ingress", "data"}},
        ),
    ):
        result = run("docker", "compose", *files, "config", "--format", "json",
                     env=environment, capture_output=True)
        services = json.loads(result.stdout)["services"]
        actual = {name: set(service["networks"]) for name, service in services.items()}
        if actual != expected:
            raise AssertionError(f"Unexpected tunnel services or networks: {actual}")
        if any(service.get("ports") for service in services.values()):
            raise AssertionError("Tunnel services must not publish ports")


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
        "client_max_body_size 12m;\n"
        "client_body_temp_path /tmp/client; proxy_temp_path /tmp/proxy;\n"
        "fastcgi_temp_path /tmp/fastcgi; uwsgi_temp_path /tmp/uwsgi; scgi_temp_path /tmp/scgi;\n"
        "server { listen 8080; default_type application/json;\n"
        + "\n".join(routes)
        + "\nlocation / { return 404; } }\n"
        # Stands in for Mailpit behind the read-only mail viewer.
        f"server {{ listen 8025; default_type application/json; location / {{ return 200 '{echo}'; }} }} }}\n"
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

    def start(self, suffix, mounts, alias=None, extra_options=()):
        name = f"{self.name}-{suffix}"
        options = self.runtime + list(extra_options) + mounts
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


def container_ip(smoke, container):
    response = run("docker", "inspect", "--format", "{{json .NetworkSettings.Networks}}",
                   container, capture_output=True)
    address = json.loads(response.stdout)[smoke.name]["IPAddress"]
    if not address or address.startswith("127."):
        raise AssertionError("API smoke client needs its internal bridge address")
    return address


def check_api_forwarding(smoke, client, web):
    client_ip = container_ip(smoke, client)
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


def check_cloudflare_forwarding_and_limits(
    smoke, *, untrusted_client, trusted_client, web, upload_path=upload_smoke_path,
):
    untrusted_ip = container_ip(smoke, untrusted_client)
    trusted_ip = container_ip(smoke, trusted_client)
    if untrusted_ip == trusted_ip:
        raise AssertionError("Trusted and untrusted smoke clients must have distinct IPs")

    def expect_upstream(response, expected):
        expect(response, 200, "application/json")
        actual = json.loads(response.body)
        if actual != expected:
            raise AssertionError(f"Expected upstream {expected}, got {actual}")

    smoke.verify(
        f"{web} ignores spoofed Cloudflare headers from untrusted peer",
        lambda: expect_upstream(
            request(
                untrusted_client, "/api/auth/refresh", server=web, method="POST",
                headers=(*client_forwarded_headers, ("CF-Connecting-IP", "198.51.100.11")),
            ),
            {
                "method": "POST", "uri": "/api/auth/refresh", "forwarded": "",
                "for": untrusted_ip, "host": "", "proto": "http",
            },
        ),
    )

    for label, client_ip_value in (("client 1", "198.51.100.11"), ("client 2", "198.51.100.12")):
        smoke.verify(
            f"{web} trusts real IP and https from cloudflared peer ({label})",
            lambda ip_val=client_ip_value: expect_upstream(
                request(
                    trusted_client, "/api/auth/refresh", server=web, method="POST",
                    headers=(
                        ("Forwarded", "for=203.0.113.99"),
                        ("X-Forwarded-For", "203.0.113.99"),
                        ("X-Forwarded-Host", "spoof.example.invalid"),
                        ("X-Forwarded-Proto", "https"),
                        ("CF-Connecting-IP", ip_val),
                    ),
                ),
                {
                    "method": "POST", "uri": "/api/auth/refresh", "forwarded": "",
                    "for": ip_val, "host": "", "proto": "https",
                },
            ),
        )

    smoke.verify(
        f"{web} rejects malformed CF-Connecting-IP and non-https scheme from trusted peer",
        lambda: expect_upstream(
            request(
                trusted_client, "/api/auth/refresh", server=web, method="POST",
                headers=(
                    ("CF-Connecting-IP", "198.51.100.11, 203.0.113.99"),
                    ("X-Forwarded-Proto", "http"),
                ),
            ),
            {
                "method": "POST", "uri": "/api/auth/refresh", "forwarded": "",
                "for": trusted_ip, "host": "", "proto": "http",
            },
        ),
    )

    smoke.verify(
        f"{web} rejects non-POST on upload prefix",
        lambda: expect(request(trusted_client, upload_path, server=web, method="GET"), 403),
    )

    smoke.verify(
        f"{web} enforces 1m body limit on standard /api route",
        lambda: expect(post_sized(trusted_client, "/api/properties", one_mb_plus_one, server=web), 413),
    )

    smoke.verify(
        f"{web} allows 2m POST on upload prefix with trusted headers",
        lambda: expect_upstream(
            post_sized(
                trusted_client, upload_path, two_mb, server=web,
                headers=(("CF-Connecting-IP", "198.51.100.11"), ("X-Forwarded-Proto", "https")),
            ),
            {
                "method": "POST", "uri": upload_path, "forwarded": "",
                "for": "198.51.100.11", "host": "", "proto": "https",
            },
        ),
    )

    smoke.verify(
        f"{web} allows exact 10m POST on upload prefix with trusted headers",
        lambda: expect_upstream(
            post_sized(
                trusted_client, upload_path, ten_mb, server=web,
                headers=(("CF-Connecting-IP", "198.51.100.12"), ("X-Forwarded-Proto", "https")),
            ),
            {
                "method": "POST", "uri": upload_path, "forwarded": "",
                "for": "198.51.100.12", "host": "", "proto": "https",
            },
        ),
    )

    smoke.verify(
        f"{web} enforces 11m body limit on upload prefix",
        lambda: expect(post_sized(trusted_client, upload_path, eleven_mb_plus_one, server=web), 413),
    )


def check_r2_egress_runtime(smoke, client, r2_egress):
    def assert_logged(expected_marker):
        for _ in range(10):
            logs = run("docker", "logs", r2_egress, capture_output=True)
            combined = (logs.stdout + logs.stderr).decode("utf-8", errors="replace")
            if expected_marker in combined:
                return
            time.sleep(0.2)
        raise AssertionError(f"Expected {expected_marker!r} in {r2_egress} logs, got {combined[-400:]!r}")

    def check_foreign_sni():
        stdout, _ = send_raw_tcp(
            client, r2_egress, 443, tls_client_hello(r2_forbidden_sni), timeout=10, half_close=True,
        )
        if stdout:
            raise AssertionError(f"Expected empty response on rejected SNI, got {len(stdout)} bytes")
        assert_logged(f'status=502 sni="{r2_forbidden_sni}"')

    def check_plaintext():
        stdout, _ = send_raw_tcp(
            client, r2_egress, 443,
            b"GET / HTTP/1.1\r\nHost: example.invalid\r\nConnection: close\r\n\r\n",
            timeout=10, half_close=True,
        )
        if stdout:
            raise AssertionError(f"Expected empty response on non-TLS traffic, got {len(stdout)} bytes")
        # Nginx logs an unset variable as "-": without TLS there is no server name to read.
        assert_logged('status=502 sni="-"')

    smoke.verify(f"{r2_egress} closes foreign SNI {r2_forbidden_sni}", check_foreign_sni)
    smoke.verify(f"{r2_egress} closes non-TLS connection without SNI", check_plaintext)


def raw_request(container, server, method, path, headers=()):
    lines = [f"{method} {path} HTTP/1.1", f"Host: {mail_host}", "Connection: close", "Content-Length: 0",
             *(f"{name}: {value}" for name, value in headers)]
    stdout, _ = send_raw_tcp(container, server, 8080, ("\r\n".join(lines) + "\r\n\r\n").encode("ascii"),
                             timeout=10)
    return parse_raw_http(stdout)


def check_mail_viewer(smoke, client, viewer):
    def check_status(method, path, status, headers=()):
        smoke.verify(
            f"{viewer} {method} {path} {dict(headers).get('Origin', '')} returns {status}",
            lambda: expect(raw_request(client, viewer, method, path, headers), status),
        )

    for path in ("/", "/api/v1/messages", "/api/v1/message/fixture"):
        check_status("GET", path, 200)
    for method, path in (
        ("POST", "/api/v1/send"), ("GET", "/api/v1/send"), ("GET", "/api/v1//send"),
        ("POST", "/api/v1/message/fixture/release"), ("DELETE", "/api/v1/messages"),
        ("PUT", "/api/v1/messages"), ("PUT", "/api/v1/chaos"),
        ("GET", "/proxy?url=http://postgres:5432"), ("GET", "/%70roxy"),
        ("GET", "/api/v1/message/fixture/link-check"),
        ("POST", "/api/events"), ("GET", "/api/events"),
    ):
        check_status(method, path, 403)
    check_status("GET", "/api/events", 403, (("Origin", "https://other.example.invalid"),))
    check_status("GET", "/api/events", 200, (("Origin", f"https://{mail_host}"),))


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

    stub = smoke.start("stub", bind(stub_conf, "/etc/nginx/nginx.conf"), alias="api",
                       extra_options=("--network-alias", "mailpit"))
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

    smoke.verify(
        "plain web enforces 1m body limit on standard /api route",
        lambda: expect(post_sized(stub, "/api/properties", one_mb_plus_one, server=plain_web), 413),
    )

    plain_ip = container_ip(smoke, plain_web)
    write_fixture(directory / "trusted-ingress" / "cloudflared.conf", f"{plain_ip} 1;\n".encode())
    write_fixture(directory / "cf.token", b"synthetic-placeholder\n")
    write_fixture(directory / "r2-allowlist.conf", f"{r2_smoke_host} {r2_smoke_host}:443;\n".encode())
    cf_web_cfg = compose_cloudflare_web_config(smoke.image, directory)
    cf_mounts = []
    for volume in cf_web_cfg["volumes"]:
        cf_mounts += bind(volume["source"], volume["target"])
    # Mount the upload tmpfs exactly as Compose declares it, so its owner and mode are tested too.
    upload_tmpfs = next(str(entry) for entry in cf_web_cfg["tmpfs"]
                        if str(entry).startswith("/var/cache/nginx:"))
    cf_web = smoke.start("cloudflare", cf_mounts, extra_options=("--tmpfs", upload_tmpfs))
    wait_for_http(cf_web)
    check_cloudflare_forwarding_and_limits(
        smoke, untrusted_client=stub, trusted_client=plain_web, web=cf_web,
    )

    r2_mounts = (
        bind(Path("infra/app/r2-egress.nginx.conf").resolve(), "/etc/nginx/nginx.conf")
        + bind(directory / "r2-allowlist.conf", "/run/tronee/r2-egress/allowlist.conf")
    )
    r2_egress = smoke.start(
        "r2-egress", r2_mounts, alias="r2-egress",
        extra_options=("--sysctl", "net.ipv4.ip_unprivileged_port_start=443"),
    )
    wait_for_tcp(r2_egress, 443)
    check_r2_egress_runtime(smoke, stub, r2_egress)

    smoke.verify("tunnel Compose project is valid", lambda: check_tunnel_compose(directory))
    viewer = smoke.start(
        "mail-viewer", bind(Path("infra/app/mail-viewer.nginx.conf").resolve(), "/etc/nginx/nginx.conf"),
    )
    wait_for_tcp(viewer, 8080)
    check_mail_viewer(smoke, stub, viewer)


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

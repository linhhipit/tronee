"""Offline unit tests for scripts/ci/web-nginx-smoke.py helpers and Cloudflare smoke assertions."""

import importlib.util
import json
from pathlib import Path
import re
import ssl
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


script = Path(__file__).with_name("web-nginx-smoke.py")
spec = importlib.util.spec_from_file_location("web_nginx_smoke", script)
SMOKE = importlib.util.module_from_spec(spec)
spec.loader.exec_module(SMOKE)


class WebNginxSmokeUnitTests(unittest.TestCase):
    def test_client_forwarded_headers_include_spoofed_cf_connecting_ip(self):
        names = {name.lower() for name, _ in SMOKE.client_forwarded_headers}
        self.assertIn("cf-connecting-ip", names)
        self.assertIn("x-forwarded-for", names)
        self.assertIn("x-forwarded-proto", names)

    def test_stub_configuration_allows_12m_body_so_413_proves_web_limit(self):
        config = SMOKE.stub_configuration().decode("utf-8")
        self.assertIn("client_max_body_size 12m;", config)

    def test_parse_raw_http_handles_standard_and_chunked_responses(self):
        plain = (
            b"HTTP/1.1 200 OK\r\n"
            b"Content-Type: application/json; charset=utf-8\r\n"
            b"Content-Length: 11\r\n"
            b"\r\n"
            b'{"ok":true}'
        )
        response = SMOKE.parse_raw_http(plain)
        self.assertEqual(response.status, 200)
        self.assertEqual(response.content_type, "application/json")
        self.assertEqual(response.body, b'{"ok":true}')

        rejected = (
            b"HTTP/1.1 413 Request Entity Too Large\r\n"
            b"Content-Type: text/html\r\n"
            b"Connection: close\r\n"
            b"\r\n"
            b"<html>413</html>"
        )
        response = SMOKE.parse_raw_http(rejected)
        self.assertEqual(response.status, 413)
        self.assertEqual(response.content_type, "text/html")

        chunked = (
            b"HTTP/1.1 200 OK\r\n"
            b"Content-Type: application/json\r\n"
            b"Transfer-Encoding: chunked\r\n"
            b"\r\n"
            b"6\r\n{\"a\":1\r\n"
            b"1\r\n}\r\n"
            b"0\r\n\r\n"
        )
        response = SMOKE.parse_raw_http(chunked)
        self.assertEqual(response.status, 200)
        self.assertEqual(response.body, b'{"a":1}')

        with self.assertRaises(AssertionError):
            SMOKE.parse_raw_http(b"")

    def test_send_raw_tcp_keeps_stdin_open_until_response_and_handles_early_close(self):
        # Simulate BusyBox nc + Nginx: read the exact payload bytes, wait briefly,
        # verify stdin is NOT prematurely closed (no EOF -> no HTTP 499), then reply and exit.
        peer_keep_open = (
            "import select, sys, time\n"
            "data = sys.stdin.buffer.read(16)\n"
            "assert data == b'0123456789abcdef'\n"
            "time.sleep(0.1)\n"
            "ready, _, _ = select.select([sys.stdin.buffer], [], [], 0.05)\n"
            "assert not ready, 'stdin closed prematurely before server response'\n"
            "sys.stdout.buffer.write(b'HTTP/1.1 200 OK\\r\\nContent-Type: application/json\\r\\n\\r\\n{\"ok\":true}')\n"
            "sys.stdout.buffer.flush()\n"
        )
        stdout, stderr = SMOKE.send_raw_tcp(
            "unit", "unit", 8080, b"0123456789abcdef",
            timeout=5, command=[sys.executable, "-c", peer_keep_open],
        )
        self.assertEqual(stderr, b"")
        parsed = SMOKE.parse_raw_http(stdout)
        self.assertEqual(parsed.status, 200)
        self.assertEqual(parsed.body, b'{"ok":true}')

        # Simulate immediate HTTP 413 early close while the client is still streaming a large body.
        peer_early_413 = (
            "import sys\n"
            "sys.stdin.buffer.read(32)\n"
            "sys.stdout.buffer.write(b'HTTP/1.1 413 Request Entity Too Large\\r\\nContent-Type: text/html\\r\\n\\r\\n413')\n"
            "sys.stdout.buffer.flush()\n"
        )
        stdout, _ = SMOKE.send_raw_tcp(
            "unit", "unit", 8080, b"X" * (2 * 1024 * 1024),
            timeout=5, command=[sys.executable, "-c", peer_early_413],
        )
        self.assertEqual(SMOKE.parse_raw_http(stdout).status, 413)

    def test_send_raw_tcp_does_not_wait_for_a_client_that_stays_attached_to_stdin(self):
        # `docker exec -i` keeps running after nc exits until its own stdin reaches EOF.
        def attached(answer):
            return [sys.executable, "-c", (
                "import sys\n"
                "sys.stdin.buffer.read(4)\n"
                f"sys.stdout.buffer.write({answer!r})\n"
                "sys.stdout.buffer.flush()\n"
                "sys.stdin.buffer.read()\n"
            )]

        for answer in (
            b"HTTP/1.1 413 Too Large\r\nContent-Length: 3\r\n\r\n413",
            b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n2\r\nok\r\n0\r\n\r\n",
        ):
            for payload in (b"ping", b"X" * (2 * 1024 * 1024)):
                stdout, _ = SMOKE.send_raw_tcp(
                    "unit", "unit", 8080, payload, timeout=10, command=attached(answer))
                self.assertEqual(stdout, answer)

        # half_close ends the same client through EOF and keeps everything it printed.
        stdout, _ = SMOKE.send_raw_tcp(
            "unit", "unit", 443, b"ping", timeout=10, command=attached(b"alert"), half_close=True)
        self.assertEqual(stdout, b"alert")

        # A truncated response is never accepted; the error shows what did arrive.
        with self.assertRaisesRegex(TimeoutError, "Content-Length: 9"):
            SMOKE.send_raw_tcp(
                "unit", "unit", 8080, b"ping", timeout=1,
                command=attached(b"HTTP/1.1 200 OK\r\nContent-Length: 9\r\n\r\nshort"))

    def test_tls_client_hello_produces_valid_sni_parsed_by_openssl(self):
        target = "forbidden.example.invalid"
        hello = SMOKE.tls_client_hello(target)
        observed = []

        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)

        def on_sni(_ssl_obj, server_name, _context):
            observed.append(server_name)
            return ssl.ALERT_DESCRIPTION_UNRECOGNIZED_NAME

        ctx.sni_callback = on_sni
        incoming = ssl.MemoryBIO()
        outgoing = ssl.MemoryBIO()
        incoming.write(hello)
        server_ssl = ctx.wrap_bio(incoming, outgoing, server_side=True)
        with self.assertRaises(ssl.SSLError):
            server_ssl.do_handshake()
        self.assertEqual(observed, [target])

    def test_check_cloudflare_forwarding_and_limits_exercises_real_ip_spoofing_and_10m_body_limits(self):
        smoke = SMOKE.Smoke("tronee-unit-smoke")
        untrusted_ip = "172.30.0.2"
        trusted_ip = "172.30.0.3"
        observed_posts = []

        def fake_inspect(*args, **kwargs):
            container = args[-1]
            ip = untrusted_ip if container == "stub" else trusted_ip
            payload = json.dumps({smoke.name: {"IPAddress": ip}}).encode()
            return subprocess.CompletedProcess(args, 0, stdout=payload, stderr=b"")

        def fake_request(container, path, host=SMOKE.dev_host, *, server="127.0.0.1", headers=(), method="GET"):
            hdrs = {k.lower(): v for k, v in headers}
            if path.startswith("/api/files/uploads/") and method != "POST":
                return SMOKE.Response(403, "text/html", b"forbidden")
            peer_ip = untrusted_ip if container == "stub" else trusted_ip
            is_trusted = container == "trusted"
            cf_ip = hdrs.get("cf-connecting-ip", "")
            valid_ip = cf_ip in {"198.51.100.11", "198.51.100.12"}
            forwarded_for = cf_ip if (is_trusted and valid_ip) else peer_ip
            proto = "https" if (is_trusted and hdrs.get("x-forwarded-proto", "").lower() == "https") else "http"
            body = json.dumps({
                "method": method,
                "uri": path,
                "forwarded": "",
                "for": forwarded_for,
                "host": "",
                "proto": proto,
            }).encode()
            return SMOKE.Response(200, "application/json", body)

        def fake_post_sized(container, path, byte_count, *, server="127.0.0.1", host=SMOKE.dev_host, headers=()):
            observed_posts.append((container, path, byte_count))
            limit = 11 * 1024 * 1024 if path.startswith("/api/files/uploads/") else 1 * 1024 * 1024
            if byte_count > limit:
                return SMOKE.Response(413, "text/html", b"too large")
            return fake_request(container, path, host=host, server=server, headers=headers, method="POST")

        with patch.object(SMOKE, "run", side_effect=fake_inspect), \
                patch.object(SMOKE, "request", side_effect=fake_request), \
                patch.object(SMOKE, "post_sized", side_effect=fake_post_sized):
            SMOKE.check_cloudflare_forwarding_and_limits(
                smoke, untrusted_client="stub", trusted_client="trusted", web="cf-web",
            )

        self.assertEqual(smoke.failed, 0)
        self.assertGreaterEqual(smoke.passed, 9)
        self.assertIn(("trusted", "/api/properties", 1048577), observed_posts)
        self.assertIn(("trusted", "/api/files/uploads/smoke-fixture", 2097152), observed_posts)
        self.assertIn(("trusted", "/api/files/uploads/smoke-fixture", 10485760), observed_posts)
        self.assertIn(("trusted", "/api/files/uploads/smoke-fixture", 11534337), observed_posts)

    def test_check_r2_egress_runtime_verifies_foreign_sni_and_plaintext_rejection(self):
        smoke = SMOKE.Smoke("tronee-unit-smoke")
        sent_payloads = []
        fake_logs = (
            b'2026-12-23T00:00:00Z status=502 sni="forbidden.example.invalid" bytes_sent=0\n'
            b'2026-12-23T00:00:01Z status=502 sni="-" bytes_sent=0\n'
        )

        def fake_send(_client, _server, port, payload, **_kwargs):
            self.assertEqual(port, 443)
            sent_payloads.append(payload)
            return b"", b""

        with patch.object(SMOKE, "send_raw_tcp", side_effect=fake_send), \
                patch.object(
                    SMOKE, "run",
                    return_value=subprocess.CompletedProcess(["docker", "logs"], 0, stdout=fake_logs, stderr=b""),
                ):
            SMOKE.check_r2_egress_runtime(smoke, "stub", "r2-egress")

        self.assertEqual(smoke.failed, 0)
        self.assertEqual(smoke.passed, 2)
        self.assertEqual(len(sent_payloads), 2)
        self.assertEqual(sent_payloads[0], SMOKE.tls_client_hello("forbidden.example.invalid"))

        # Must fail if r2-egress returns unexpected data instead of closing the socket.
        bad_smoke = SMOKE.Smoke("tronee-unit-smoke")
        with patch.object(SMOKE, "send_raw_tcp", return_value=(b"leaked", b"")):
            with self.assertRaises(AssertionError):
                SMOKE.check_r2_egress_runtime(bad_smoke, "stub", "r2-egress")

    def test_mail_viewer_checks_fail_when_a_write_or_fetch_reaches_mailpit(self):
        def viewer(open_path=None):
            def respond(_client, _server, method, path, headers=()):
                allowed = (method == "GET" and path in {"/", "/api/v1/messages", "/api/v1/message/fixture"}) or (
                    path == "/api/events" and method == "GET"
                    and dict(headers).get("Origin") == f"https://{SMOKE.mail_host}")
                return SMOKE.Response(200 if allowed or path == open_path else 403, "application/json", b"{}")
            return respond

        smoke = SMOKE.Smoke("tronee-unit-smoke")
        with patch.object(SMOKE, "raw_request", side_effect=viewer()):
            SMOKE.check_mail_viewer(smoke, "stub", "viewer")
        self.assertEqual((smoke.passed, smoke.failed), (17, 0))
        for path in ("/api/v1/send", "/proxy?url=http://postgres:5432", "/api/events"):
            with patch.object(SMOKE, "raw_request", side_effect=viewer(path)):
                with self.assertRaises(AssertionError):
                    SMOKE.check_mail_viewer(SMOKE.Smoke("tronee-unit-smoke"), "stub", "viewer")

    def test_tunnel_compose_rejects_cloudflared_on_data_network(self):
        ingress = {"cloudflare_ingress": {}, "cloudflare_egress": {}}

        def fake_run(*args, **kwargs):
            services = {"cloudflared": {"networks": dict(ingress)}}
            if "infra/app/compose.dev-mail-viewer.yaml" in args:
                services["cloudflared"]["networks"]["mail_ingress"] = {}
                services["cloudflared"]["networks"].update(extra)
                services["mail-viewer"] = {"networks": {"mail_ingress": {}, "data": {}}}
            return subprocess.CompletedProcess(args, 0, stdout=json.dumps({"services": services}).encode())

        extra = {}
        with patch.object(SMOKE, "run", side_effect=fake_run):
            SMOKE.check_tunnel_compose(Path("/unused"))
            extra["data"] = {}
            with self.assertRaises(AssertionError):
                SMOKE.check_tunnel_compose(Path("/unused"))

    def test_overlay_environment_supplies_every_required_compose_variable(self):
        app = Path(__file__).resolve().parents[2] / "infra" / "app"
        cases = (
            (lambda: SMOKE.compose_cloudflare_web_config("img:local", Path("/unused")),
             ("compose.yaml", "compose.dev.yaml", "compose.dev-cloudflare.yaml")),
            (lambda: SMOKE.check_tunnel_compose(Path("/unused")),
             ("compose.dev-tunnel.yaml", "compose.dev-mail-viewer.yaml")),
        )
        for call, files in cases:
            captured = []

            def fake_run(*args, **kwargs):
                captured.append(kwargs["env"])
                raise AssertionError("stop after capturing the environment")

            with patch.object(SMOKE, "run", side_effect=fake_run), self.assertRaises(AssertionError):
                call()
            for name in files:
                required = set(re.findall(r"\$\{(\w+):\?", (app / name).read_text(encoding="utf-8")))
                self.assertLessEqual(required, set(captured[0]), name)

    def test_compose_cloudflare_web_config_rejects_missing_mounts_or_small_tmpfs(self):
        with tempfile.TemporaryDirectory() as tmp:
            directory = Path(tmp)
            good_model = {
                "services": {
                    "web": {
                        "volumes": [
                            {
                                "type": "bind",
                                "source": str(directory / "trusted-ingress"),
                                "target": "/run/tronee/dev-ingress/nginx/trusted-ingress",
                                "read_only": True,
                            },
                            {
                                "type": "bind",
                                "source": str(directory / "dev-upload-temp.conf"),
                                "target": "/run/tronee/dev-ingress/nginx/upload-temp/client-temp.conf",
                                "read_only": True,
                            },
                        ],
                        "tmpfs": [
                            "/tmp:rw,nosuid,nodev,noexec,size=64m",
                            "/var/cache/nginx:rw,nosuid,nodev,noexec,size=128m",
                        ],
                    },
                },
            }
            with patch.object(
                SMOKE, "run",
                return_value=subprocess.CompletedProcess(["docker"], 0, stdout=json.dumps(good_model).encode()),
            ):
                web_cfg = SMOKE.compose_cloudflare_web_config("img:local", directory)
            self.assertEqual(len(web_cfg["volumes"]), 2)

            bad_model = json.loads(json.dumps(good_model))
            bad_model["services"]["web"]["tmpfs"] = ["/tmp:rw,nosuid,nodev,noexec,size=64m"]
            with patch.object(
                SMOKE, "run",
                return_value=subprocess.CompletedProcess(["docker"], 0, stdout=json.dumps(bad_model).encode()),
            ):
                with self.assertRaises(AssertionError):
                    SMOKE.compose_cloudflare_web_config("img:local", directory)


if __name__ == "__main__":
    unittest.main()

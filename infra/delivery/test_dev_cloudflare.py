"""Unit tests for static validation of the Development Cloudflare, tunnel and R2 egress overlay."""

from pathlib import Path
import re
import subprocess
import tempfile
import unittest

import validate_dev_cloudflare as validator


APP_DIR = Path(__file__).resolve().parent.parent / "app"
GUARD_DIR = Path(__file__).resolve().parent / "egress-guard"


def sample_env():
    return {
        "TRONEE_DEV_HOSTNAME": "dev.example.invalid",
        "TRONEE_DEV_APP_SUBNET": "172.30.20.0/28",
        "TRONEE_DEV_WEB_IP": "172.30.20.10",
        "TRONEE_DEV_CLOUDFLARE_INGRESS_SUBNET": "172.30.21.0/28",
        "TRONEE_DEV_CLOUDFLARED_IP": "172.30.21.10",
        "TRONEE_DEV_MAIL_INGRESS_SUBNET": "172.30.22.0/28",
        "TRONEE_DEV_R2_EGRESS_SUBNET": "172.30.23.0/28",
        "TRONEE_DEV_TUNNEL_EGRESS_SUBNET": "172.30.24.0/28",
        "TRONEE_DEV_R2_API_SUBNET": "172.30.25.0/28",
        "TRONEE_R2_ENDPOINT_HOST": "0123456789abcdef0123456789abcdef.r2.cloudflarestorage.com",
        "TRONEE_CLOUDFLARED_TOKEN_FILE": "/etc/tronee-apps/development/cloudflared/tunnel.token",
        "TRONEE_DEV_INGRESS_CONFIG_DIR": "/etc/tronee-apps/development/trusted-ingress",
        "TRONEE_DEV_R2_EGRESS_ALLOWLIST_FILE": "/etc/tronee-apps/development/r2-egress-allowlist.conf",
        "TRONEE_DEV_KEYRING_DIR": "/etc/tronee-apps/development/keyring",
    }


def sample_api_env():
    # DEV allows reusing one R2 API keypair for Public and Private buckets (Production must separate).
    return {
        "ForwardedHeaders__KnownProxies__0": "172.30.20.10",
        "Identity__KeyRingPath": "/run/tronee/keyring",
        "Notifications__WebOrigin": "https://dev.example.invalid",
        "ObjectStorage__Endpoint": "https://0123456789abcdef0123456789abcdef.r2.cloudflarestorage.com",
        "ObjectStorage__Public__Bucket": "tronee-dev-public",
        "ObjectStorage__Public__AccessKeyId": "<synthetic-dev-r2-id>",
        "ObjectStorage__Public__SecretAccessKey": "<synthetic-dev-r2-secret>",
        "ObjectStorage__Public__BaseUrl": "https://media-dev.example.invalid",
        "ObjectStorage__Private__Bucket": "example-private",
        "ObjectStorage__Private__AccessKeyId": "<synthetic-dev-r2-id>",
        "ObjectStorage__Private__SecretAccessKey": "<synthetic-dev-r2-secret>",
        "Kyc__Mode": "Simulated",
    }


class StaticComposeMergeTests(unittest.TestCase):
    def test_split_apps_and_tunnel_compose_satisfy_isolation_and_pinned_digests(self):
        merged_apps, tunnel, tunnel_with_mail = validator.validate_repository_compose(APP_DIR)
        self.assertEqual(merged_apps["name"], "tronee-dev-apps")
        self.assertEqual(set(merged_apps["services"]), {"api", "web", "r2-egress"})
        self.assertEqual(
            set(merged_apps["networks"]),
            {"application", "data", "cloudflare_ingress", "r2_api", "r2_egress"},
        )
        self.assertEqual(merged_apps["networks"]["cloudflare_ingress"]["name"], "tronee-dev_cloudflare_ingress")
        self.assertEqual(
            merged_apps["services"]["r2-egress"]["image"],
            validator.read_web_dockerfile_nginx_image(APP_DIR),
        )

        self.assertEqual(tunnel["name"], "tronee-dev-tunnel")
        self.assertEqual(set(tunnel["services"]), {"cloudflared"})
        self.assertEqual(set(tunnel["networks"]), {"cloudflare_ingress", "cloudflare_egress"})
        self.assertTrue(tunnel["networks"]["cloudflare_ingress"]["external"])
        self.assertEqual(tunnel["networks"]["cloudflare_ingress"]["name"], "tronee-dev_cloudflare_ingress")
        self.assertEqual(tunnel["services"]["cloudflared"]["image"], validator.PINNED_CLOUDFLARED_IMAGE)
        self.assertEqual(tunnel["services"]["cloudflared"]["user"], "65532:65532")

        self.assertEqual(set(tunnel_with_mail["services"]), {"cloudflared", "mail-viewer"})
        self.assertNotIn("data", tunnel_with_mail["services"]["cloudflared"]["networks"])
        self.assertEqual(
            tunnel_with_mail["services"]["mail-viewer"]["image"],
            validator.read_web_dockerfile_nginx_image(APP_DIR),
        )

    def test_testing_and_plain_dev_compose_remain_unchanged(self):
        plain_dev = validator.merge_compose_files([APP_DIR / "compose.yaml", APP_DIR / "compose.dev.yaml"])
        self.assertEqual(set(plain_dev["services"]), {"api", "web"})
        self.assertEqual(set(plain_dev["networks"]), {"application", "data"})
        self.assertNotIn("volumes", plain_dev["services"]["web"])
        self.assertNotIn("ipam", plain_dev["networks"]["application"])

        testing = validator.merge_compose_files([APP_DIR / "compose.yaml", APP_DIR / "compose.test.yaml"])
        self.assertEqual(set(testing["services"]), {"api", "web"})
        self.assertEqual(set(testing["networks"]), {"application", "data"})
        self.assertEqual(testing["services"]["api"]["environment"]["ASPNETCORE_ENVIRONMENT"], "Testing")
        self.assertNotIn("volumes", testing["services"]["web"])
        self.assertNotIn("ipam", testing["networks"]["application"])

    def test_rejects_cloudflared_on_application_or_published_ports_or_unpinned_image(self):
        tunnel = validator.merge_compose_files([APP_DIR / "compose.dev-tunnel.yaml"])
        tunnel["services"]["cloudflared"]["networks"]["application"] = {}
        with self.assertRaisesRegex(ValueError, "cloudflared"):
            validator.verify_dev_tunnel(tunnel)

        tunnel = validator.merge_compose_files([APP_DIR / "compose.dev-tunnel.yaml"])
        tunnel["services"]["cloudflared"]["ports"] = ["8080:8080"]
        with self.assertRaisesRegex(ValueError, "ports"):
            validator.verify_dev_tunnel(tunnel)

        tunnel = validator.merge_compose_files([APP_DIR / "compose.dev-tunnel.yaml"])
        tunnel["services"]["cloudflared"]["image"] = "cloudflare/cloudflared:latest"
        with self.assertRaisesRegex(ValueError, "digest"):
            validator.verify_dev_tunnel(tunnel)

    def test_rejects_inline_token_in_command_or_env(self):
        for mutation in (
            lambda s: s["command"].extend(["--token", "inline-secret"]),
            lambda s: s.setdefault("environment", {}).update({"TUNNEL_TOKEN": "inline-secret"}),
        ):
            tunnel = validator.merge_compose_files([APP_DIR / "compose.dev-tunnel.yaml"])
            mutation(tunnel["services"]["cloudflared"])
            with self.assertRaisesRegex(ValueError, "token"):
                validator.verify_dev_tunnel(tunnel)

    def test_rejects_cloudflared_on_data_network_in_mail_viewer_overlay(self):
        tunnel_with_mail = validator.merge_compose_files([
            APP_DIR / "compose.dev-tunnel.yaml",
            APP_DIR / "compose.dev-mail-viewer.yaml",
        ])
        tunnel_with_mail["services"]["cloudflared"]["networks"]["data"] = {}
        with self.assertRaisesRegex(ValueError, "tronee-dev_private"):
            validator.verify_dev_mail_viewer(tunnel_with_mail)

    def test_mail_viewer_nginx_rejects_missing_read_only_guard(self):
        conf = (APP_DIR / "mail-viewer.nginx.conf").read_text(encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "GET and HEAD"):
            validator.verify_mail_viewer_nginx(conf.replace("limit_except GET HEAD { deny all; }", ""))
        with self.assertRaisesRegex(ValueError, "mailpit:8025"):
            validator.verify_mail_viewer_nginx(conf.replace("http://mailpit:8025", "http://postgres:5432"))

    def test_mail_viewer_nginx_rejects_server_side_fetch_and_foreign_websocket(self):
        conf = (APP_DIR / "mail-viewer.nginx.conf").read_text(encoding="utf-8")
        for location in ("^/proxy(?:/|$)", "^/api/v1/message/[^/]+/link-check(?:/|$)"):
            with self.assertRaisesRegex(ValueError, "server-side fetch"):
                validator.verify_mail_viewer_nginx(conf.replace(location, "^/unused$"))
        with self.assertRaisesRegex(ValueError, "own origin"):
            validator.verify_mail_viewer_nginx(
                conf.replace("if ($tronee_ws_origin_allowed = 0) { return 403; }", ""))

    def test_mail_viewer_websocket_origin_pattern_matches_only_its_own_host(self):
        conf = (APP_DIR / "mail-viewer.nginx.conf").read_text(encoding="utf-8")
        pattern = re.search(r"'~(\^https://.+?)' 1;", conf).group(1)
        host = "mail-dev.example.invalid"
        self.assertRegex(f"https://{host}|{host}", pattern)
        for origin in ("", "null", f"http://{host}", "https://other.invalid", f"https://{host}.other.invalid"):
            self.assertNotRegex(f"{origin}|{host}", pattern)

    def test_rejects_cloudflared_without_public_dns(self):
        tunnel = validator.merge_compose_files([APP_DIR / "compose.dev-tunnel.yaml"])
        del tunnel["services"]["cloudflared"]["dns"]
        with self.assertRaisesRegex(ValueError, "DNS"):
            validator.verify_dev_tunnel(tunnel)

    def test_rejects_missing_egress_bridge_names_or_api_on_non_internal_network(self):
        merged_apps = validator.merge_compose_files([
            APP_DIR / "compose.yaml",
            APP_DIR / "compose.dev.yaml",
            APP_DIR / "compose.dev-cloudflare.yaml",
        ])
        del merged_apps["networks"]["r2_egress"]["driver_opts"]
        with self.assertRaisesRegex(ValueError, "bridge name"):
            validator.verify_merged_dev_apps(merged_apps)

        tunnel = validator.merge_compose_files([APP_DIR / "compose.dev-tunnel.yaml"])
        del tunnel["networks"]["cloudflare_egress"]["driver_opts"]
        with self.assertRaisesRegex(ValueError, "bridge name"):
            validator.verify_dev_tunnel(tunnel)

        merged_apps = validator.merge_compose_files([
            APP_DIR / "compose.yaml",
            APP_DIR / "compose.dev.yaml",
            APP_DIR / "compose.dev-cloudflare.yaml",
        ])
        merged_apps["services"]["api"]["networks"]["r2_egress"] = {}
        with self.assertRaisesRegex(ValueError, "internal"):
            validator.verify_merged_dev_apps(merged_apps)

        merged_apps = validator.merge_compose_files([
            APP_DIR / "compose.yaml",
            APP_DIR / "compose.dev.yaml",
            APP_DIR / "compose.dev-cloudflare.yaml",
        ])
        merged_apps["services"]["api"]["volumes"][0]["read_only"] = True
        with self.assertRaisesRegex(ValueError, "key ring"):
            validator.verify_merged_dev_apps(merged_apps)


class StaticNginxAndForwardingTests(unittest.TestCase):
    def test_repository_nginx_files_pass_static_checks(self):
        validator.validate_repository_nginx(APP_DIR)

    def test_trusted_ingress_ip_and_scheme_forwarding_simulation(self):
        conf_text = (APP_DIR / "nginx.conf").read_text(encoding="utf-8")
        trusted_ip = "172.30.21.10"

        ip, proto = validator.simulate_web_forwarding(
            conf_text,
            trusted_ips=set(),
            remote_addr="172.30.20.50",
            scheme="http",
            cf_connecting_ip="198.51.100.11",
            x_forwarded_proto="https",
        )
        self.assertEqual((ip, proto), ("172.30.20.50", "http"))

        ip, proto = validator.simulate_web_forwarding(
            conf_text,
            trusted_ips={trusted_ip},
            remote_addr="172.30.21.99",
            scheme="http",
            cf_connecting_ip="198.51.100.11",
            x_forwarded_proto="https",
        )
        self.assertEqual((ip, proto), ("172.30.21.99", "http"))

        first = validator.simulate_web_forwarding(
            conf_text,
            trusted_ips={trusted_ip},
            remote_addr=trusted_ip,
            scheme="http",
            cf_connecting_ip="198.51.100.11",
            x_forwarded_proto="https",
        )
        second = validator.simulate_web_forwarding(
            conf_text,
            trusted_ips={trusted_ip},
            remote_addr=trusted_ip,
            scheme="http",
            cf_connecting_ip="198.51.100.12",
            x_forwarded_proto="HTTPS",
        )
        self.assertEqual(first, ("198.51.100.11", "https"))
        self.assertEqual(second, ("198.51.100.12", "https"))
        self.assertNotEqual(first[0], second[0])

        for candidate in ("2001:db8::1", "::ffff:198.51.100.10"):
            ip, proto = validator.simulate_web_forwarding(
                conf_text,
                trusted_ips={trusted_ip},
                remote_addr=trusted_ip,
                scheme="http",
                cf_connecting_ip=candidate,
                x_forwarded_proto="https",
            )
            self.assertEqual((ip, proto), (candidate, "https"))

        for bad in ("", "198.51.100.11, 203.0.113.1", "999.1.1.1", "198.51.100.11:443", "bad-ip"):
            ip, proto = validator.simulate_web_forwarding(
                conf_text,
                trusted_ips={trusted_ip},
                remote_addr=trusted_ip,
                scheme="http",
                cf_connecting_ip=bad,
                x_forwarded_proto="https",
            )
            self.assertEqual(ip, trusted_ip, bad)
            self.assertEqual(proto, "https")

        ip, proto = validator.simulate_web_forwarding(
            conf_text,
            trusted_ips={trusted_ip},
            remote_addr=trusted_ip,
            scheme="http",
            cf_connecting_ip="198.51.100.11",
            x_forwarded_proto="http",
        )
        self.assertEqual((ip, proto), ("198.51.100.11", "http"))

    def test_rejects_insufficient_or_duplicate_web_upload_tmpfs(self):
        merged = validator.merge_compose_files([
            APP_DIR / "compose.yaml",
            APP_DIR / "compose.dev.yaml",
            APP_DIR / "compose.dev-cloudflare.yaml",
        ])
        merged["services"]["web"]["tmpfs"] = [
            "/tmp:rw,nosuid,nodev,noexec,size=64m",
            "/var/cache/nginx:rw,nosuid,nodev,noexec,size=64m",
        ]
        with self.assertRaisesRegex(ValueError, "128m"):
            validator.verify_merged_dev_apps(merged)

        merged["services"]["web"]["tmpfs"] = [
            "/tmp:rw,nosuid,nodev,noexec,size=64m",
            "/var/cache/nginx:rw,nosuid,nodev,noexec,size=128m",
        ]
        with self.assertRaisesRegex(ValueError, "nginx user"):
            validator.verify_merged_dev_apps(merged)

        merged = validator.merge_compose_files([
            APP_DIR / "compose.yaml",
            APP_DIR / "compose.dev.yaml",
            APP_DIR / "compose.dev-cloudflare.yaml",
        ])
        merged["services"]["web"]["tmpfs"] = [
            "/tmp:rw,nosuid,nodev,noexec,size=64m",
            "/tmp:rw,nosuid,nodev,noexec,size=128m",
        ]
        with self.assertRaisesRegex(ValueError, "duplicate tmpfs"):
            validator.verify_merged_dev_apps(merged)

    def test_r2_egress_rejects_docker_loop_resolver(self):
        bad_conf = (APP_DIR / "r2-egress.nginx.conf").read_text(encoding="utf-8").replace(
            "1.1.1.1 1.0.0.1", "127.0.0.11"
        )
        with self.assertRaisesRegex(ValueError, "127.0.0.11"):
            validator.verify_r2_egress_nginx(bad_conf)

    def test_r2_egress_requires_map_bucket_that_fits_endpoint_name(self):
        conf = (APP_DIR / "r2-egress.nginx.conf").read_text(encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "map_hash_bucket_size"):
            validator.verify_r2_egress_nginx(conf.replace("    map_hash_bucket_size 128;\n", ""))

    def test_upload_location_rejects_missing_post_limit_or_wrong_timeout(self):
        nginx_text = (APP_DIR / "nginx.conf").read_text(encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "limit_except POST"):
            validator.verify_web_nginx(nginx_text.replace("limit_except POST { deny all; }", ""))
        with self.assertRaisesRegex(ValueError, "proxy_read_timeout 75s"):
            validator.verify_web_nginx(nginx_text.replace("proxy_read_timeout 75s;", "proxy_read_timeout 15s;"))
        with self.assertRaisesRegex(ValueError, "proxy_request_buffering on"):
            validator.verify_web_nginx(nginx_text.replace("proxy_request_buffering on;", "proxy_request_buffering off;"))


class RuntimeParametersValidationTests(unittest.TestCase):
    def test_valid_overlay_and_api_env_pass_including_shared_dev_r2_key(self):
        validator.validate_overlay_env(sample_env(), existing_subnets=["172.18.0.0/16"])
        validator.validate_api_env(
            sample_api_env(),
            expected_web_ip="172.30.20.10",
            expected_r2_host="0123456789abcdef0123456789abcdef.r2.cloudflarestorage.com",
            expected_dev_hostname="dev.example.invalid",
        )

    def test_rejects_invalid_hostname_overlapping_subnets_and_bad_ips(self):
        for bad_host in ("https://dev.example.invalid", "*.example.invalid", "dev.example.invalid/", "localhost"):
            env = sample_env()
            env["TRONEE_DEV_HOSTNAME"] = bad_host
            with self.assertRaisesRegex(ValueError, "TRONEE_DEV_HOSTNAME"):
                validator.validate_overlay_env(env)

        env = sample_env()
        env["TRONEE_DEV_CLOUDFLARE_INGRESS_SUBNET"] = "172.30.20.0/28"
        with self.assertRaisesRegex(ValueError, "overlap"):
            validator.validate_overlay_env(env)

        with self.assertRaisesRegex(ValueError, "overlap"):
            validator.validate_overlay_env(sample_env(), existing_subnets=["172.30.20.0/24"])

        env = sample_env()
        env["TRONEE_DEV_WEB_IP"] = "172.30.21.10"
        with self.assertRaisesRegex(ValueError, "TRONEE_DEV_WEB_IP"):
            validator.validate_overlay_env(env)

        env = sample_env()
        env["TRONEE_DEV_WEB_IP"] = "172.30.20.1"
        with self.assertRaisesRegex(ValueError, "gateway"):
            validator.validate_overlay_env(env)

        env = sample_env()
        env["TRONEE_R2_ENDPOINT_HOST"] = "example.com"
        with self.assertRaisesRegex(ValueError, "R2 endpoint"):
            validator.validate_overlay_env(env)

    def test_rejects_overlap_for_each_of_the_six_subnets(self):
        names = [name for name in sample_env() if name.endswith("_SUBNET")]
        self.assertEqual(len(names), 6)
        for name in names:
            with self.assertRaisesRegex(ValueError, name):
                validator.validate_overlay_env(sample_env(), existing_subnets=[sample_env()[name]])
        env = sample_env()
        env["TRONEE_DEV_TUNNEL_EGRESS_SUBNET"] = env["TRONEE_DEV_R2_EGRESS_SUBNET"]
        with self.assertRaisesRegex(ValueError, "overlap"):
            validator.validate_overlay_env(env)

    def test_rejects_tunnel_that_depends_on_udp(self):
        tunnel = validator.merge_compose_files([APP_DIR / "compose.dev-tunnel.yaml"])
        tunnel["services"]["cloudflared"]["command"].remove("http2")
        with self.assertRaisesRegex(ValueError, "TCP only"):
            validator.verify_dev_tunnel(tunnel)

    def test_rejects_missing_or_mismatched_api_env_keys(self):
        kwargs = dict(
            expected_web_ip="172.30.20.10",
            expected_r2_host="0123456789abcdef0123456789abcdef.r2.cloudflarestorage.com",
            expected_dev_hostname="dev.example.invalid",
        )

        api = sample_api_env()
        api["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true"
        with self.assertRaisesRegex(ValueError, "ASPNETCORE_FORWARDEDHEADERS_ENABLED"):
            validator.validate_api_env(api, **kwargs)

        api = sample_api_env()
        api["ForwardedHeaders__KnownProxies__0"] = "172.30.20.99"
        with self.assertRaisesRegex(ValueError, "KnownProxies"):
            validator.validate_api_env(api, **kwargs)

        api = sample_api_env()
        api["Identity__KeyRingPath"] = "/tmp/ephemeral"
        with self.assertRaisesRegex(ValueError, "Identity__KeyRingPath"):
            validator.validate_api_env(api, **kwargs)

        api = sample_api_env()
        api["Notifications__WebOrigin"] = "https://other.example.invalid"
        with self.assertRaisesRegex(ValueError, "Notifications__WebOrigin"):
            validator.validate_api_env(api, **kwargs)

        api = sample_api_env()
        api["ObjectStorage__Public__BaseUrl"] = "https://dev.example.invalid"
        with self.assertRaisesRegex(ValueError, "Access"):
            validator.validate_api_env(api, **kwargs)

        api = sample_api_env()
        api["Kyc__Mode"] = "Live"
        with self.assertRaisesRegex(ValueError, "Kyc__Mode"):
            validator.validate_api_env(api, **kwargs)

        for key in validator.REQUIRED_R2_AND_KYC_KEYS:
            api = sample_api_env()
            del api[key]
            with self.assertRaisesRegex(ValueError, key):
                validator.validate_api_env(api, **kwargs)

    def test_render_r2_allowlist_and_trusted_ingress_files(self):
        host = "0123456789abcdef0123456789abcdef.r2.cloudflarestorage.com"
        self.assertEqual(validator.render_r2_allowlist(host), f"{host} {host}:443;\n")
        self.assertEqual(validator.render_trusted_ingress("172.30.21.10"), "172.30.21.10 1;\n")
        with self.assertRaises(ValueError):
            validator.render_trusted_ingress("not-an-ip")

    def test_edge_env_file_allows_non_secret_params_and_rejects_secrets(self):
        with tempfile.TemporaryDirectory() as directory:
            edge_path = Path(directory) / "edge.env"
            lines = [f"{k}={v}" for k, v in sample_env().items()]
            edge_path.write_text("\n".join(lines) + "\n", encoding="utf-8")
            parsed = validator.validate_edge_env_file(edge_path, existing_subnets=["172.18.0.0/16"])
            self.assertEqual(parsed["TRONEE_DEV_WEB_IP"], "172.30.20.10")
            self.assertEqual(parsed["TRONEE_DEV_HOSTNAME"], "dev.example.invalid")

            edge_path.write_text("\n".join(lines + ["TUNNEL_TOKEN=<should-not-be-here>"]) + "\n",
                                 encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "non-secret"):
                validator.validate_edge_env_file(edge_path)

    def test_parse_raw_env_file_handles_comments_and_equals(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "api.env"
            path.write_text("# comment\n\nKyc__Mode=Simulated\nObjectStorage__Public__BaseUrl=https://media.example.invalid?a=b\n",
                            encoding="utf-8")
            parsed = validator.parse_raw_env_file(path)
            self.assertEqual(parsed, {
                "Kyc__Mode": "Simulated",
                "ObjectStorage__Public__BaseUrl": "https://media.example.invalid?a=b",
            })


class EgressGuardTests(unittest.TestCase):
    """The guard names bridges, networks and an image that the compose files own."""

    @classmethod
    def setUpClass(cls):
        cls.path = GUARD_DIR / "tronee-dev-egress-guard"
        cls.script = cls.path.read_text(encoding="utf-8")
        cls.apps, cls.tunnel, _ = validator.validate_repository_compose(APP_DIR)

    def test_script_parses(self):
        subprocess.run(["bash", "-n", str(self.path)], check=True)

    def test_every_bridge_and_network_matches_compose(self):
        expected = {}
        for project in (self.apps, self.tunnel):
            for key, network in project["networks"].items():
                bridge = (network.get("driver_opts") or {}).get("com.docker.network.bridge.name")
                if bridge:
                    expected[bridge] = network.get("name", f"{project['name']}_{key}")
        self.assertEqual(len(expected), 2)
        declared = re.search(r"^declare -A network=\((.+)\)$", self.script, re.M).group(1)
        self.assertEqual(dict(re.findall(r"\[([^]]+)\]=(\S+)", declared)), expected)
        bridges = re.search(r"^bridges=\((.+)\)$", self.script, re.M).group(1)
        self.assertEqual(set(bridges.split()), set(expected))

    def test_probe_image_is_the_one_already_on_the_host(self):
        image = re.search(r"^nginx_img='(.+)'$", self.script, re.M).group(1)
        self.assertEqual(image, self.apps["services"]["r2-egress"]["image"])

    def test_example_config_has_every_setting_and_no_value(self):
        example = (GUARD_DIR / "tronee-dev-egress-guard.env.example").read_text(encoding="utf-8")
        settings = [line for line in example.splitlines() if line and not line.startswith("#")]
        self.assertEqual(settings, ["host_ip=", "vpc_cidr=", "vpc_probe=", "block_tailnet_early="])

    def test_service_applies_the_installed_script_before_docker(self):
        unit = (GUARD_DIR / "tronee-dev-egress-guard.service").read_text(encoding="utf-8")
        self.assertIn("ExecStart=/usr/local/sbin/tronee-dev-egress-guard apply\n", unit)
        self.assertIn("Before=docker.service\n", unit)


if __name__ == "__main__":
    unittest.main()

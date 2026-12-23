#!/usr/bin/env python3
"""Static validator and config renderer for the Development Cloudflare, tunnel and R2 overlay."""

import argparse
import copy
import ipaddress
import os
from pathlib import Path
import re
import sys

import yaml


PINNED_CLOUDFLARED_IMAGE = (
    "docker.io/cloudflare/cloudflared:2026.12.2"
    "@sha256:1984c699f48667554b8249e4f4953bf3d217ec20a9f6974a3770fb79712087e4"
)
PINNED_NGINX_IMAGE = (
    "docker.io/library/nginx:stable-alpine"
    "@sha256:e34b30a4e3653605a212b827a52133b54fb40b187547e5899ecd5f0cbe5f9e90"
)
ingress_network_name = "tronee-dev_cloudflare_ingress"
R2_HOST = re.compile(r"^[0-9a-f]{32}(?:\.[a-z0-9-]+)?\.r2\.cloudflarestorage\.com$")
DEV_HOSTNAME = re.compile(
    r"^(?=.{1,253}$)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$"
)
MAP_REGEX_ENTRY = re.compile(r"^\s*'(~\*?)(.+?)'\s+(\S+)\s*;\s*$")
TMPFS_SIZE_MB = re.compile(r"(?:^|,)size=(\d+)m(?:,|$)")

REQUIRED_R2_AND_KYC_KEYS = (
    "Identity__KeyRingPath",
    "Notifications__WebOrigin",
    "ObjectStorage__Endpoint",
    "ObjectStorage__Public__Bucket",
    "ObjectStorage__Public__AccessKeyId",
    "ObjectStorage__Public__SecretAccessKey",
    "ObjectStorage__Public__BaseUrl",
    "ObjectStorage__Private__Bucket",
    "ObjectStorage__Private__AccessKeyId",
    "ObjectStorage__Private__SecretAccessKey",
    "Kyc__Mode",
)
ALLOWED_EDGE_ENV_KEYS = frozenset({
    "TRONEE_DEV_R2_API_SUBNET",
    "TRONEE_DEV_R2_EGRESS_SUBNET",
    "TRONEE_DEV_TUNNEL_EGRESS_SUBNET",
    "TRONEE_DEV_MAIL_INGRESS_SUBNET",
    "TRONEE_DEV_HOSTNAME",
    "TRONEE_DEV_MAIL_HOSTNAME",
    "TRONEE_DEV_APP_SUBNET",
    "TRONEE_DEV_WEB_IP",
    "TRONEE_DEV_CLOUDFLARE_INGRESS_SUBNET",
    "TRONEE_DEV_CLOUDFLARED_IP",
    "TRONEE_R2_ENDPOINT_HOST",
    "TRONEE_CLOUDFLARED_TOKEN_FILE",
    "TRONEE_DEV_INGRESS_CONFIG_DIR",
    "TRONEE_DEV_R2_EGRESS_ALLOWLIST_FILE",
    "TRONEE_DEV_KEYRING_DIR",
})


def require(condition, message):
    if not condition:
        raise ValueError(message)


def _normalize_service_networks(networks):
    if networks is None:
        return {}
    if isinstance(networks, list):
        return {name: {} for name in networks}
    if isinstance(networks, dict):
        return {name: ({} if cfg is None else copy.deepcopy(cfg)) for name, cfg in networks.items()}
    raise ValueError("Unsupported service networks shape")


def _deep_merge(base, override):
    result = copy.deepcopy(base)
    for key, value in override.items():
        if key not in result:
            result[key] = copy.deepcopy(value)
        elif isinstance(result[key], dict) and isinstance(value, dict):
            result[key] = _deep_merge(result[key], value)
        elif isinstance(result[key], list) and isinstance(value, list):
            merged = list(result[key])
            for item in value:
                if item not in merged:
                    merged.append(copy.deepcopy(item))
            result[key] = merged
        else:
            result[key] = copy.deepcopy(value)
    return result


def merge_compose_files(paths):
    merged = {}
    for path in paths:
        doc = yaml.safe_load(Path(path).read_text(encoding="utf-8")) or {}
        if "services" in doc:
            for svc in doc["services"].values():
                if isinstance(svc, dict) and "networks" in svc:
                    svc["networks"] = _normalize_service_networks(svc["networks"])
        if "services" in merged:
            for svc in merged["services"].values():
                if isinstance(svc, dict) and "networks" in svc:
                    svc["networks"] = _normalize_service_networks(svc["networks"])
        merged = _deep_merge(merged, doc)
    return merged


def _check_service_hardening(name, service):
    require(service.get("platform") == "linux/amd64", f"{name} must pin platform linux/amd64")
    require(service.get("read_only") is True, f"{name} must run with read_only: true")
    require("ALL" in (service.get("cap_drop") or []), f"{name} must drop ALL capabilities")
    require(
        "no-new-privileges:true" in (service.get("security_opt") or []),
        f"{name} must enable no-new-privileges:true",
    )
    require(not service.get("privileged"), f"{name} must not run privileged")
    require(not service.get("ports"), f"{name} must not publish host ports")
    require(not service.get("network_mode"), f"{name} must not override network_mode")
    require(not service.get("volumes_from"), f"{name} must not inherit volumes_from")
    logging = service.get("logging") or {}
    require(logging.get("driver") == "json-file", f"{name} must use bounded json-file logging")
    options = logging.get("options") or {}
    require(bool(options.get("max-size")) and bool(options.get("max-file")), f"{name} logging must be bounded")
    tmpfs_entries = service.get("tmpfs") or []
    mount_points = [str(item).split(":", 1)[0] for item in tmpfs_entries]
    require(len(mount_points) == len(set(mount_points)), f"{name} has duplicate tmpfs mount points")


def _check_readonly_binds(name, volumes):
    for mount in volumes:
        require(mount.get("type") == "bind", f"{name} volume must use explicit bind type")
        require(mount.get("read_only") is True, f"{name} bind mount must be read_only")
        bind = mount.get("bind") or {}
        require(bind.get("create_host_path") is False, f"{name} bind mount must set create_host_path: false")


def verify_merged_dev_apps(merged, *, expected_nginx_image=PINNED_NGINX_IMAGE):
    require(merged.get("name") == "tronee-dev-apps", "Merged DEV project name must be tronee-dev-apps")
    services = merged.get("services") or {}
    networks = merged.get("networks") or {}

    require(
        set(services) == {"api", "web", "r2-egress"},
        f"Unexpected services in tronee-dev-apps overlay: {sorted(services)}",
    )
    require(
        set(networks) == {"application", "data", "cloudflare_ingress", "r2_api", "r2_egress"},
        f"Unexpected networks in tronee-dev-apps overlay: {sorted(networks)}",
    )

    for net_name in ("application", "cloudflare_ingress", "r2_api"):
        net = networks[net_name]
        require(net.get("internal") is True, f"Network {net_name} must be internal: true")
        require(net.get("enable_ipv6") is False, f"Network {net_name} must disable IPv6")
        opts = net.get("driver_opts") or {}
        require(
            opts.get("com.docker.network.bridge.gateway_mode_ipv4") == "isolated",
            f"Network {net_name} must use isolated IPv4 gateway mode",
        )
    require(
        networks["cloudflare_ingress"].get("name") == ingress_network_name,
        f"cloudflare_ingress must use fixed network name {ingress_network_name}",
    )

    r2_egress_net = networks["r2_egress"]
    require(r2_egress_net.get("internal") is False, "Network r2_egress must be an explicit egress network")
    require(r2_egress_net.get("enable_ipv6") is False, "Network r2_egress must disable IPv6")
    r2_bridge = (r2_egress_net.get("driver_opts") or {}).get("com.docker.network.bridge.name")
    require(r2_bridge == "tronee-r2-eg" and len(r2_bridge) <= 15,
            "Network r2_egress must pin bridge name tronee-r2-eg for deterministic DOCKER-USER rules")

    data_net = networks["data"]
    require(data_net.get("external") is True and data_net.get("name") == "tronee-dev_private",
            "Data network must remain external tronee-dev_private")

    for net_name, var_name in (
        ("application", "TRONEE_DEV_APP_SUBNET"),
        ("cloudflare_ingress", "TRONEE_DEV_CLOUDFLARE_INGRESS_SUBNET"),
        ("r2_api", "TRONEE_DEV_R2_API_SUBNET"),
        ("r2_egress", "TRONEE_DEV_R2_EGRESS_SUBNET"),
    ):
        ipam_cfg = ((networks[net_name].get("ipam") or {}).get("config")) or []
        require(len(ipam_cfg) == 1 and f"${{{var_name}:?" in str(ipam_cfg[0].get("subnet", "")),
                f"Network {net_name} must parameterize IPAM subnet via required variable {var_name}")

    for svc_name, svc in services.items():
        _check_service_hardening(svc_name, svc)

    # API must remain strictly on internal networks only and mount persistent writable key ring.
    api = services["api"]
    api_nets = set(api.get("networks") or {})
    require(api_nets == {"application", "data", "r2_api"},
            f"api must connect only to internal networks (application, data, r2_api), got {sorted(api_nets)}")
    for net_name in api_nets:
        is_internal = net_name == "data" or networks[net_name].get("internal") is True
        require(is_internal, f"api network {net_name} must be internal")
    api_volumes = api.get("volumes") or []
    require(len(api_volumes) == 1, "api DEV overlay must mount exactly one persistent key ring directory")
    kr = api_volumes[0]
    require(kr.get("type") == "bind" and kr.get("target") == "/run/tronee/keyring"
            and kr.get("read_only") is False
            and (kr.get("bind") or {}).get("create_host_path") is False
            and "${TRONEE_DEV_KEYRING_DIR:?" in str(kr.get("source", "")),
            "api key ring mount must be a writable bind to /run/tronee/keyring with create_host_path: false")

    # Web must stay strictly internal with fixed IP on application, 128m upload tmpfs,
    # and read-only trusted-ingress + upload-temp mounts.
    web = services["web"]
    web_nets = web.get("networks") or {}
    require(set(web_nets) == {"application", "cloudflare_ingress"},
            f"web must connect only to application and cloudflare_ingress, got {sorted(web_nets)}")
    require(
        "${TRONEE_DEV_WEB_IP:?" in str((web_nets.get("application") or {}).get("ipv4_address", "")),
        "web must assign fixed ipv4_address via required TRONEE_DEV_WEB_IP",
    )
    require(
        "web" in ((web_nets.get("cloudflare_ingress") or {}).get("aliases") or []),
        "web must expose alias 'web' on cloudflare_ingress for tronee-dev-tunnel",
    )
    web_tmpfs = {
        str(item).split(":", 1)[0]: str(item).split(":", 1)[1] if ":" in str(item) else ""
        for item in (web.get("tmpfs") or [])
    }
    require("/tmp" in web_tmpfs and "/var/cache/nginx" in web_tmpfs,
            "web must mount both /tmp and dedicated /var/cache/nginx tmpfs for buffered uploads")
    size_match = TMPFS_SIZE_MB.search(web_tmpfs["/var/cache/nginx"])
    require(size_match is not None and int(size_match.group(1)) >= 128,
            "web /var/cache/nginx tmpfs must be at least 128m (8 concurrent 11m uploads + headroom)")
    require({"uid=101", "gid=101", "mode=0700"} <= set(web_tmpfs["/var/cache/nginx"].split(",")),
            "web /var/cache/nginx tmpfs must belong to the nginx user (uid=101,gid=101,mode=0700)")
    web_volumes = web.get("volumes") or []
    require(len(web_volumes) == 2,
            "web DEV Cloudflare overlay must mount trusted-ingress directory and dev-upload-temp.conf")
    _check_readonly_binds("web", web_volumes)
    web_targets = {mount.get("target") for mount in web_volumes}
    require(web_targets == {
        "/run/tronee/dev-ingress/nginx/trusted-ingress",
        "/run/tronee/dev-ingress/nginx/upload-temp/client-temp.conf",
    }, f"Unexpected web DEV ingress mount targets: {sorted(web_targets)}")

    # r2-egress: pinned nginx digest matching web.Dockerfile, SNI passthrough only.
    r2 = services["r2-egress"]
    require(r2.get("image") == expected_nginx_image,
            f"r2-egress image must pin exact web.Dockerfile Nginx digest {expected_nginx_image}")
    r2_nets = r2.get("networks") or {}
    require(set(r2_nets) == {"r2_api", "r2_egress"},
            f"r2-egress must connect only to r2_api and r2_egress, got {sorted(r2_nets)}")
    aliases = (r2_nets.get("r2_api") or {}).get("aliases") or []
    require(len(aliases) == 1 and "${TRONEE_R2_ENDPOINT_HOST:?" in str(aliases[0]),
            "r2-egress must expose exact R2 endpoint hostname alias via required TRONEE_R2_ENDPOINT_HOST")
    r2_volumes = r2.get("volumes") or []
    require(len(r2_volumes) == 2, "r2-egress must mount nginx.conf and SNI allowlist read-only")
    _check_readonly_binds("r2-egress", r2_volumes)
    require(str(r2.get("user")) == "101:101", "r2-egress must run as non-root nginx user 101:101")
    sysctls = r2.get("sysctls") or {}
    require(str(sysctls.get("net.ipv4.ip_unprivileged_port_start")) == "443",
            "r2-egress must allow unprivileged bind to port 443 via namespaced sysctl")


def _require_subnet_variable(network, var_name):
    config = (network.get("ipam") or {}).get("config") or []
    require(len(config) == 1 and f"${{{var_name}:?" in str(config[0].get("subnet", "")),
            f"Network must parameterize IPAM subnet via required variable {var_name}")


def verify_dev_tunnel(tunnel):
    require(tunnel.get("name") == "tronee-dev-tunnel",
            "Tunnel Compose project name must be tronee-dev-tunnel")
    services = tunnel.get("services") or {}
    networks = tunnel.get("networks") or {}
    secrets = tunnel.get("secrets") or {}

    require(set(services) == {"cloudflared"},
            f"tronee-dev-tunnel must contain only cloudflared, got {sorted(services)}")
    require(set(networks) == {"cloudflare_ingress", "cloudflare_egress"},
            f"tronee-dev-tunnel networks must be cloudflare_ingress and cloudflare_egress, got {sorted(networks)}")

    ingress = networks["cloudflare_ingress"]
    require(ingress.get("external") is True and ingress.get("name") == ingress_network_name,
            f"tronee-dev-tunnel cloudflare_ingress must reference external {ingress_network_name}")
    egress = networks["cloudflare_egress"]
    require(egress.get("internal") is False and egress.get("enable_ipv6") is False,
            "tronee-dev-tunnel cloudflare_egress must be IPv4-only egress bridge")
    cf_bridge = (egress.get("driver_opts") or {}).get("com.docker.network.bridge.name")
    require(cf_bridge == "tronee-cf-eg" and len(cf_bridge) <= 15,
            "Network cloudflare_egress must pin bridge name tronee-cf-eg for deterministic DOCKER-USER rules")

    _require_subnet_variable(egress, "TRONEE_DEV_TUNNEL_EGRESS_SUBNET")

    cf = services["cloudflared"]
    _check_service_hardening("cloudflared", cf)
    require(cf.get("image") == PINNED_CLOUDFLARED_IMAGE,
            f"cloudflared image must pin exact approved digest {PINNED_CLOUDFLARED_IMAGE}")
    require(str(cf.get("user")) == "65532:65532", "cloudflared must run as verified non-root user 65532:65532")
    cf_nets = cf.get("networks") or {}
    require(set(cf_nets) == {"cloudflare_ingress", "cloudflare_egress"},
            f"cloudflared must connect only to cloudflare_ingress and cloudflare_egress, got {sorted(cf_nets)}")
    require(
        "${TRONEE_DEV_CLOUDFLARED_IP:?" in str((cf_nets.get("cloudflare_ingress") or {}).get("ipv4_address", "")),
        "cloudflared must assign fixed ipv4_address via required TRONEE_DEV_CLOUDFLARED_IP",
    )
    cf_cmd = [str(part) for part in (cf.get("command") or [])]
    require(any(cf_cmd[i:i + 2] == ["--protocol", "http2"] for i in range(len(cf_cmd))),
            "cloudflared must use http2 so the tunnel works with TCP only")
    require(cf.get("dns") == ["1.1.1.1", "1.0.0.1"],
            "cloudflared must use public DNS so blocking link-local addresses cannot break it")
    require("--token" not in cf_cmd and not any(part.startswith("--token=") for part in cf_cmd),
            "cloudflared must never pass tunnel token on the command line")
    require("--token-file" in cf_cmd and "/run/secrets/cloudflared_tunnel_token" in cf_cmd,
            "cloudflared must read tunnel token via --token-file /run/secrets/cloudflared_tunnel_token")
    cf_env = cf.get("environment") or {}
    env_keys = set(cf_env.keys()) if isinstance(cf_env, dict) else {str(e).split("=", 1)[0] for e in cf_env}
    require(not any("TOKEN" in key.upper() for key in env_keys),
            "cloudflared must never receive tunnel token through environment variables")
    require(not cf.get("env_file"), "cloudflared must not load env_file")
    require("cloudflared_tunnel_token" in (cf.get("secrets") or []),
            "cloudflared must mount cloudflared_tunnel_token secret")
    token_secret = secrets.get("cloudflared_tunnel_token") or {}
    require("${TRONEE_CLOUDFLARED_TOKEN_FILE:?" in str(token_secret.get("file", "")),
            "cloudflared_tunnel_token secret must require TRONEE_CLOUDFLARED_TOKEN_FILE")


def verify_dev_mail_viewer(merged_tunnel, *, expected_nginx_image=PINNED_NGINX_IMAGE):
    require(merged_tunnel.get("name") == "tronee-dev-tunnel",
            "Mail viewer overlay must attach to project tronee-dev-tunnel")
    services = merged_tunnel.get("services") or {}
    networks = merged_tunnel.get("networks") or {}
    require(set(services) == {"cloudflared", "mail-viewer"},
            f"Tunnel + mail viewer services must be cloudflared and mail-viewer, got {sorted(services)}")
    require(set(networks) == {"cloudflare_ingress", "cloudflare_egress", "mail_ingress", "data"},
            f"Unexpected networks in tunnel + mail viewer overlay: {sorted(networks)}")

    mail_ingress = networks["mail_ingress"]
    require(mail_ingress.get("internal") is True and mail_ingress.get("enable_ipv6") is False,
            "mail_ingress must be an internal IPv4-only network")
    require((mail_ingress.get("driver_opts") or {}).get("com.docker.network.bridge.gateway_mode_ipv4") == "isolated",
            "mail_ingress must use isolated IPv4 gateway mode")
    _require_subnet_variable(mail_ingress, "TRONEE_DEV_MAIL_INGRESS_SUBNET")
    data_net = networks["data"]
    require(data_net.get("external") is True and data_net.get("name") == "tronee-dev_private",
            "mail-viewer data network must reference external tronee-dev_private")

    cf = services["cloudflared"]
    cf_nets = set(cf.get("networks") or {})
    require(cf_nets == {"cloudflare_ingress", "cloudflare_egress", "mail_ingress"},
            f"cloudflared must never join tronee-dev_private/data or application, got {sorted(cf_nets)}")

    mv = services["mail-viewer"]
    _check_service_hardening("mail-viewer", mv)
    require(mv.get("image") == expected_nginx_image,
            f"mail-viewer image must pin exact web.Dockerfile Nginx digest {expected_nginx_image}")
    require(str(mv.get("user")) == "101:101", "mail-viewer must run as non-root nginx user 101:101")
    mv_nets = mv.get("networks") or {}
    require(set(mv_nets) == {"mail_ingress", "data"},
            f"mail-viewer must connect only to mail_ingress and data, got {sorted(mv_nets)}")
    require("mail-viewer" in ((mv_nets.get("mail_ingress") or {}).get("aliases") or []),
            "mail-viewer must expose alias 'mail-viewer' on mail_ingress")
    mv_volumes = mv.get("volumes") or []
    require(len(mv_volumes) == 1, "mail-viewer must mount only mail-viewer.nginx.conf")
    _check_readonly_binds("mail-viewer", mv_volumes)
    require(mv_volumes[0].get("target") == "/etc/nginx/nginx.conf",
            "mail-viewer config mount target must be /etc/nginx/nginx.conf")


def read_web_dockerfile_nginx_image(app_dir):
    dockerfile = (Path(app_dir) / "web.Dockerfile").read_text(encoding="utf-8")
    matches = re.findall(r"^FROM\s+(docker\.io/library/nginx:\S+@sha256:[0-9a-f]{64})\s*$", dockerfile, re.M)
    require(len(matches) == 1, "Could not resolve pinned Nginx image from infra/app/web.Dockerfile")
    return matches[0]


def validate_repository_compose(app_dir):
    app = Path(app_dir)
    # Verify plain DEV and Testing stacks are untouched when overlay is not enabled.
    plain_dev = merge_compose_files([app / "compose.yaml", app / "compose.dev.yaml"])
    require(set(plain_dev["services"]) == {"api", "web"}, "Plain DEV compose services changed")
    require(set(plain_dev["networks"]) == {"application", "data"}, "Plain DEV compose networks changed")
    require("ipam" not in plain_dev["networks"]["application"], "Base/plain DEV must not force IPAM")

    testing = merge_compose_files([app / "compose.yaml", app / "compose.test.yaml"])
    require(set(testing["services"]) == {"api", "web"}, "Testing compose services changed")
    require(set(testing["networks"]) == {"application", "data"}, "Testing compose networks changed")
    require("ipam" not in testing["networks"]["application"], "Testing must not force IPAM")

    nginx_image = read_web_dockerfile_nginx_image(app)
    merged_apps = merge_compose_files([
        app / "compose.yaml",
        app / "compose.dev.yaml",
        app / "compose.dev-cloudflare.yaml",
    ])
    verify_merged_dev_apps(merged_apps, expected_nginx_image=nginx_image)

    tunnel = merge_compose_files([app / "compose.dev-tunnel.yaml"])
    verify_dev_tunnel(tunnel)

    tunnel_with_mail = merge_compose_files([
        app / "compose.dev-tunnel.yaml",
        app / "compose.dev-mail-viewer.yaml",
    ])
    verify_dev_mail_viewer(tunnel_with_mail, expected_nginx_image=nginx_image)
    return merged_apps, tunnel, tunnel_with_mail


def check_nginx_braces(text, label):
    depth = 0
    in_single = False
    in_double = False
    escape = False
    for line_no, raw_line in enumerate(text.splitlines(), 1):
        for ch in raw_line:
            if escape:
                escape = False
                continue
            if ch == "\\" and (in_single or in_double):
                escape = True
                continue
            if ch == "#" and not in_single and not in_double:
                break
            if ch == "'" and not in_double:
                in_single = not in_single
            elif ch == '"' and not in_single:
                in_double = not in_double
            elif not in_single and not in_double:
                if ch == "{":
                    depth += 1
                elif ch == "}":
                    depth -= 1
                    require(depth >= 0, f"{label}:{line_no}: unmatched closing brace")
        require(not in_single and not in_double, f"{label}:{line_no}: unterminated quote")
    require(depth == 0, f"{label}: unclosed block brace (depth={depth})")


def _extract_map_block(conf_text, target_var):
    pattern = re.compile(rf"map\s+\S+\s+{re.escape(target_var)}\s*\{{(.*?)\n\s*\}}", re.S)
    match = pattern.search(conf_text)
    require(match is not None, f"Missing Nginx map block for {target_var}")
    return match.group(1)


def simulate_web_forwarding(conf_text, *, trusted_ips, remote_addr, scheme,
                            cf_connecting_ip="", x_forwarded_proto=""):
    trusted = "1" if remote_addr in trusted_ips else "0"

    def eval_map(var_name, input_value, default_value):
        body = _extract_map_block(conf_text, var_name)
        for line in body.splitlines():
            match = MAP_REGEX_ENTRY.match(line)
            if not match:
                continue
            prefix, regex_text, output = match.groups()
            flags = re.IGNORECASE if prefix == "~*" else 0
            found = re.search(regex_text, input_value, flags)
            if found:
                if output == "$1":
                    return found.group(1)
                return output
        return default_value

    client_ip = eval_map("$tronee_client_ip", f"{trusted}:{cf_connecting_ip}", remote_addr)
    proto = eval_map("$tronee_forwarded_proto", f"{trusted}:{x_forwarded_proto}", scheme)
    return client_ip, proto


def verify_web_nginx(text):
    check_nginx_braces(text, "infra/app/nginx.conf")
    require("include /run/tronee/dev-ingress/nginx/trusted-ingress/*.conf;" in text,
            "nginx.conf must include trusted-ingress map entries")
    require("map $remote_addr $tronee_trusted_ingress" in text,
            "nginx.conf must define $tronee_trusted_ingress map")
    require('map "$tronee_trusted_ingress:$http_cf_connecting_ip" $tronee_client_ip' in text,
            "nginx.conf must derive $tronee_client_ip from trusted ingress and CF-Connecting-IP")
    require('map "$tronee_trusted_ingress:$http_x_forwarded_proto" $tronee_forwarded_proto' in text,
            "nginx.conf must derive $tronee_forwarded_proto from trusted ingress and X-Forwarded-Proto")
    upload_pos = text.find("location ~ ^/api/files/uploads(?:/|$)")
    api_pos = text.find("location ~ ^/api(?:/|$)")
    require(upload_pos != -1 and api_pos != -1 and upload_pos < api_pos,
            "upload location ~ ^/api/files/uploads(?:/|$) must appear before catch-all location ~ ^/api(?:/|$)")
    upload_block = text[upload_pos:api_pos]
    api_block = text[api_pos:]
    for directive in (
        "limit_except POST { deny all; }",
        "client_max_body_size 11m;",
        "client_body_timeout 60s;",
        "proxy_request_buffering on;",
        "include /run/tronee/dev-ingress/nginx/upload-temp/*.conf;",
        "proxy_send_timeout 75s;",
        "proxy_read_timeout 75s;",
        'proxy_set_header Forwarded "";',
        'proxy_set_header X-Forwarded-Host "";',
        "proxy_set_header X-Forwarded-For $tronee_client_ip;",
        "proxy_set_header X-Forwarded-Proto $tronee_forwarded_proto;",
    ):
        require(directive in upload_block, f"upload location missing required directive: {directive}")
    for directive in (
        "client_max_body_size 1m;",
        "proxy_read_timeout 15s;",
        'proxy_set_header Forwarded "";',
        'proxy_set_header X-Forwarded-Host "";',
        "proxy_set_header X-Forwarded-For $tronee_client_ip;",
        "proxy_set_header X-Forwarded-Proto $tronee_forwarded_proto;",
    ):
        require(directive in api_block, f"default /api location missing required directive: {directive}")


def verify_upload_temp_conf(text):
    check_nginx_braces(text, "infra/app/dev-upload-temp.conf")
    require("client_body_temp_path /var/cache/nginx/client_uploads;" in text,
            "dev-upload-temp.conf must direct upload temp files to /var/cache/nginx/client_uploads")


def verify_r2_egress_nginx(text):
    check_nginx_braces(text, "infra/app/r2-egress.nginx.conf")
    require("stream {" in text, "r2-egress.nginx.conf must define a stream block")
    require("ssl_preread on;" in text, "r2-egress.nginx.conf must enable ssl_preread")
    require("map_hash_bucket_size 128;" in text,
            "r2-egress.nginx.conf must raise map_hash_bucket_size for R2 endpoint names")
    require("listen 443;" in text, "r2-egress.nginx.conf must listen on TCP port 443")
    require("default 127.0.0.1:1;" in text, "r2-egress.nginx.conf must fail closed for unknown SNI")
    require("include /run/tronee/r2-egress/allowlist.conf;" in text,
            "r2-egress.nginx.conf must include explicit allowlist")
    require("proxy_pass $r2_upstream;" in text, "r2-egress.nginx.conf must proxy to mapped $r2_upstream")
    resolver_lines = [line.strip() for line in text.splitlines() if line.strip().startswith("resolver ")]
    require(bool(resolver_lines), "r2-egress.nginx.conf must configure an explicit external DNS resolver")
    require(all("127.0.0.11" not in line for line in resolver_lines),
            "r2-egress.nginx.conf must never use Docker resolver 127.0.0.11 (would loop to its own alias)")


def verify_mail_viewer_nginx(text):
    check_nginx_braces(text, "infra/app/mail-viewer.nginx.conf")
    require("set $mailpit http://mailpit:8025;" in text,
            "mail-viewer.nginx.conf must proxy exclusively to fixed http://mailpit:8025")
    require("limit_except GET HEAD { deny all; }" in text,
            "mail-viewer.nginx.conf must allow only GET and HEAD on Mailpit UI/API")
    require("location = /api/events" in text and "limit_except GET { deny all; }" in text,
            "mail-viewer.nginx.conf must restrict WebSocket events to GET /api/events")
    require("proxy_set_header Upgrade $http_upgrade;" in text
            and "proxy_set_header Connection $tronee_ws_connection;" in text,
            "mail-viewer.nginx.conf must allow WebSocket upgrade only on /api/events")
    require("location ~ ^/api/v1/(?:send|relay|chaos)(?:/|$)" in text and "return 403;" in text,
            "mail-viewer.nginx.conf must explicitly block send, relay and chaos endpoints")
    for location in ("location ~ ^/proxy(?:/|$)", "location ~ ^/api/v1/message/[^/]+/link-check(?:/|$)"):
        require(re.search(re.escape(location) + r"\s*\{\s*return 403;", text) is not None,
                f"mail-viewer.nginx.conf must block server-side fetch endpoint: {location}")
    require("if ($tronee_ws_origin_allowed = 0) { return 403; }" in text
            and "proxy_set_header Host $http_host;" in text,
            "mail-viewer.nginx.conf must allow WebSocket only from its own origin")


def validate_repository_nginx(app_dir):
    app = Path(app_dir)
    verify_web_nginx((app / "nginx.conf").read_text(encoding="utf-8"))
    verify_upload_temp_conf((app / "dev-upload-temp.conf").read_text(encoding="utf-8"))
    verify_r2_egress_nginx((app / "r2-egress.nginx.conf").read_text(encoding="utf-8"))
    verify_mail_viewer_nginx((app / "mail-viewer.nginx.conf").read_text(encoding="utf-8"))


def render_r2_allowlist(r2_host):
    require(R2_HOST.fullmatch(r2_host) is not None,
            "Invalid R2 endpoint hostname (expected <32-hex>[.<jurisdiction>].r2.cloudflarestorage.com)")
    return f"{r2_host} {r2_host}:443;\n"


def render_trusted_ingress(cloudflared_ip):
    try:
        addr = ipaddress.IPv4Address(cloudflared_ip)
    except ValueError:
        raise ValueError("Trusted ingress IP must be a valid IPv4 address") from None
    require(addr.is_private and not addr.is_loopback, "Trusted ingress IP must be a private non-loopback IPv4")
    return f"{addr} 1;\n"


def _parse_private_subnet(name, value):
    require(bool(value), f"Missing required {name}")
    try:
        net = ipaddress.IPv4Network(value, strict=True)
    except ValueError:
        raise ValueError(f"{name} must be a valid IPv4 CIDR") from None
    require(net.is_private and not net.is_loopback and not net.is_link_local,
            f"{name} must be a private RFC1918 IPv4 CIDR")
    require(net.prefixlen <= 29, f"{name} must provide enough host addresses (prefix <= /29)")
    return net


def _check_usable_ip(name, value, subnet):
    require(bool(value), f"Missing required {name}")
    try:
        addr = ipaddress.IPv4Address(value)
    except ValueError:
        raise ValueError(f"{name} must be a valid IPv4 address") from None
    require(addr in subnet, f"{name} ({addr}) must lie inside {subnet}")
    require(addr != subnet.network_address and addr != subnet.broadcast_address,
            f"{name} must not be network or broadcast address")
    gateway = subnet.network_address + 1
    require(addr != gateway, f"{name} must not collide with Docker bridge gateway {gateway}")
    return addr


def validate_overlay_env(env, *, existing_subnets=()):
    hostname = env.get("TRONEE_DEV_HOSTNAME", "")
    require(DEV_HOSTNAME.fullmatch(hostname) is not None,
            "TRONEE_DEV_HOSTNAME must be a lowercase DNS hostname without scheme, port or wildcard")
    mail_hostname = env.get("TRONEE_DEV_MAIL_HOSTNAME")
    if mail_hostname is not None and mail_hostname != "":
        require(DEV_HOSTNAME.fullmatch(mail_hostname) is not None and mail_hostname != hostname,
                "TRONEE_DEV_MAIL_HOSTNAME must be a distinct valid DNS hostname without scheme or wildcard")

    app_subnet = _parse_private_subnet("TRONEE_DEV_APP_SUBNET", env.get("TRONEE_DEV_APP_SUBNET"))
    cf_subnet = _parse_private_subnet(
        "TRONEE_DEV_CLOUDFLARE_INGRESS_SUBNET", env.get("TRONEE_DEV_CLOUDFLARE_INGRESS_SUBNET"),
    )
    subnets = {"TRONEE_DEV_APP_SUBNET": app_subnet, "TRONEE_DEV_CLOUDFLARE_INGRESS_SUBNET": cf_subnet}
    for name in ("TRONEE_DEV_R2_API_SUBNET", "TRONEE_DEV_R2_EGRESS_SUBNET",
                 "TRONEE_DEV_TUNNEL_EGRESS_SUBNET", "TRONEE_DEV_MAIL_INGRESS_SUBNET"):
        subnets[name] = _parse_private_subnet(name, env.get(name))
    names = list(subnets)
    for index, name in enumerate(names):
        for other in names[index + 1:]:
            require(not subnets[name].overlaps(subnets[other]), f"{name} and {other} must not overlap")
    for raw in existing_subnets:
        existing = ipaddress.IPv4Network(raw, strict=False)
        for name, subnet in subnets.items():
            require(not subnet.overlaps(existing), f"{name} ({subnet}) must not overlap existing subnet {existing}")

    _check_usable_ip("TRONEE_DEV_WEB_IP", env.get("TRONEE_DEV_WEB_IP"), app_subnet)
    _check_usable_ip("TRONEE_DEV_CLOUDFLARED_IP", env.get("TRONEE_DEV_CLOUDFLARED_IP"), cf_subnet)

    r2_host = env.get("TRONEE_R2_ENDPOINT_HOST", "")
    require(R2_HOST.fullmatch(r2_host) is not None,
            "TRONEE_R2_ENDPOINT_HOST must be an exact Cloudflare R2 endpoint hostname")

    for path_var in (
        "TRONEE_CLOUDFLARED_TOKEN_FILE",
        "TRONEE_DEV_INGRESS_CONFIG_DIR",
        "TRONEE_DEV_R2_EGRESS_ALLOWLIST_FILE",
        "TRONEE_DEV_KEYRING_DIR",
    ):
        value = env.get(path_var, "")
        require(value.startswith("/") and ".." not in Path(value).parts,
                f"{path_var} must be a canonical absolute path")


def parse_raw_env_file(path):
    values = {}
    for line_no, raw in enumerate(Path(path).read_text(encoding="utf-8").splitlines(), 1):
        stripped = raw.strip()
        if not stripped or stripped.startswith("#"):
            continue
        require("=" in raw, f"{path}:{line_no}: expected KEY=value line")
        key, val = raw.split("=", 1)
        values[key.strip()] = val
    return values


def validate_edge_env_file(path, *, existing_subnets=()):
    edge_env = parse_raw_env_file(path)
    unexpected = sorted(set(edge_env) - ALLOWED_EDGE_ENV_KEYS)
    require(not unexpected,
            f"edge.env must contain only non-secret overlay parameters, unexpected keys: {', '.join(unexpected)}")
    validate_overlay_env(edge_env, existing_subnets=existing_subnets)
    return edge_env


def validate_api_env(api_env, *, expected_web_ip, expected_r2_host, expected_dev_hostname):
    require(not api_env.get("ASPNETCORE_FORWARDEDHEADERS_ENABLED"),
            "ASPNETCORE_FORWARDEDHEADERS_ENABLED must remain unset")
    require(api_env.get("ForwardedHeaders__KnownProxies__0") == expected_web_ip,
            "ForwardedHeaders__KnownProxies__0 must exactly match TRONEE_DEV_WEB_IP")
    for key in REQUIRED_R2_AND_KYC_KEYS:
        require(bool(api_env.get(key, "").strip()), f"Missing required API environment key: {key}")
    require(api_env["Identity__KeyRingPath"] == "/run/tronee/keyring",
            "Identity__KeyRingPath must point to the persistent container mount /run/tronee/keyring")
    require(api_env["Notifications__WebOrigin"] == f"https://{expected_dev_hostname}",
            "Notifications__WebOrigin must match https://<TRONEE_DEV_HOSTNAME>")
    require(api_env["ObjectStorage__Endpoint"] == f"https://{expected_r2_host}",
            "ObjectStorage__Endpoint must match https://<TRONEE_R2_ENDPOINT_HOST>")
    require(api_env["ObjectStorage__Public__BaseUrl"].startswith("https://"),
            "ObjectStorage__Public__BaseUrl must use https://")
    require(api_env["ObjectStorage__Public__BaseUrl"] != f"https://{expected_dev_hostname}",
            "ObjectStorage__Public__BaseUrl must use a public image hostname not behind Access")
    require(api_env["ObjectStorage__Public__Bucket"] != api_env["ObjectStorage__Private__Bucket"],
            "Public and private R2 buckets must be distinct")
    require(api_env["Kyc__Mode"] == "Simulated",
            "Development demo requires Kyc__Mode=Simulated")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)

    repo_cmd = sub.add_parser("check-repo", help="Validate repository Compose and Nginx files statically")
    repo_cmd.add_argument("--app-dir", default="infra/app")

    all_cmd = sub.add_parser("check-all", help="Validate repository files plus runtime overlay and API env")
    all_cmd.add_argument("--app-dir", default="infra/app")
    all_cmd.add_argument("--edge-env", type=Path, default=None,
                         help="Root-managed non-secret overlay env file (e.g. /etc/tronee-apps/development/edge.env)")
    all_cmd.add_argument("--api-env", required=True, type=Path)
    all_cmd.add_argument("--existing-subnet", action="append", default=[])

    r2_cmd = sub.add_parser("render-r2-allowlist", help="Render R2 SNI allowlist Nginx fragment")
    r2_cmd.add_argument("r2_host")

    ing_cmd = sub.add_parser("render-trusted-ingress", help="Render trusted cloudflared IP map entry")
    ing_cmd.add_argument("cloudflared_ip")

    args = parser.parse_args(argv)
    try:
        if args.command == "check-repo":
            validate_repository_compose(args.app_dir)
            validate_repository_nginx(args.app_dir)
            print("Repository DEV Cloudflare Compose, tunnel and Nginx static checks passed.")
        elif args.command == "check-all":
            validate_repository_compose(args.app_dir)
            validate_repository_nginx(args.app_dir)
            if args.edge_env is not None:
                overlay_env = validate_edge_env_file(args.edge_env, existing_subnets=args.existing_subnet)
            else:
                validate_overlay_env(os.environ, existing_subnets=args.existing_subnet)
                overlay_env = os.environ
            api_env = parse_raw_env_file(args.api_env)
            validate_api_env(
                api_env,
                expected_web_ip=overlay_env["TRONEE_DEV_WEB_IP"],
                expected_r2_host=overlay_env["TRONEE_R2_ENDPOINT_HOST"],
                expected_dev_hostname=overlay_env["TRONEE_DEV_HOSTNAME"],
            )
            print("Repository, edge.env IPAM/hostname parameters and API environment checks passed.")
        elif args.command == "render-r2-allowlist":
            sys.stdout.write(render_r2_allowlist(args.r2_host))
        elif args.command == "render-trusted-ingress":
            sys.stdout.write(render_trusted_ingress(args.cloudflared_ip))
    except (OSError, ValueError, KeyError, yaml.YAMLError) as error:
        print(f"Validation failed: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

#!/usr/bin/env python3
"""Validate and select Development releases without contacting Docker or a registry."""

import argparse
import hashlib
import json
import re
import sys
import tarfile
from pathlib import Path

REGISTRY = "ghcr.io/linhhipit/tronee"
SERVICES = ("api", "web")
REVISION = re.compile(r"[0-9a-f]{40}")
DIGEST = re.compile(r"sha256:[0-9a-f]{64}")
OCI_MANIFEST = "application/vnd.oci.image.manifest.v1+json"


def check(condition, message):
    if not condition:
        raise ValueError(message)


def read_blob(archive, descriptor, retain=False):
    digest = descriptor["digest"]
    check(DIGEST.fullmatch(digest), "invalid OCI descriptor digest")
    member = archive.getmember("blobs/sha256/" + digest.removeprefix("sha256:"))
    check(member.isfile() and member.size == descriptor["size"], "invalid OCI blob size/type")
    with archive.extractfile(member) as blob:
        if retain:
            content = blob.read()
            checksum = hashlib.sha256(content).hexdigest()
        else:
            content = None
            checksum = hashlib.file_digest(blob, "sha256").hexdigest()
    check(digest == "sha256:" + checksum, "OCI blob checksum mismatch")
    return content


def image_digest(path, revision):
    with tarfile.open(path, "r:") as archive:
        with archive.extractfile("index.json") as index_file:
            index = json.load(index_file)
        (descriptor,) = index["manifests"]
        check(descriptor["mediaType"] == OCI_MANIFEST, "expected one OCI image manifest")
        manifest = json.loads(read_blob(archive, descriptor, retain=True))
        config = json.loads(read_blob(archive, manifest["config"], retain=True))
        check(config["os"] == "linux" and config["architecture"] == "amd64", "expected linux/amd64")
        check(
            config["config"]["Labels"]["org.opencontainers.image.revision"] == revision,
            "OCI revision label mismatch",
        )
        for layer in manifest["layers"]:
            read_blob(archive, layer)
        return descriptor["digest"]


def release_from_archives(directory, revision):
    check(REVISION.fullmatch(revision), "expected a full lowercase Git SHA")
    images = {}
    for service in SERVICES:
        digest = image_digest(directory / f"{service}.oci.tar", revision)
        images[service] = f"{REGISTRY}-{service}@{digest}"
    return {"schema": 1, "revision": revision, "images": images}


def load_release(path):
    release = json.loads(path.read_bytes())
    check(set(release) == {"schema", "revision", "images"} and release["schema"] == 1,
          "invalid release manifest schema")
    check(REVISION.fullmatch(release["revision"]), "invalid release revision")
    check(set(release["images"]) == set(SERVICES), "expected exactly API and Web images")
    for service in SERVICES:
        prefix = f"{REGISTRY}-{service}@"
        image = release["images"][service]
        check(image.startswith(prefix) and DIGEST.fullmatch(image[len(prefix):]),
              f"{service} must use the approved repository and an immutable digest")
    return release


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    archive = commands.add_parser("from-archives")
    archive.add_argument("directory", type=Path)
    archive.add_argument("revision")
    select = commands.add_parser("select")
    select.add_argument("manifest", type=Path)
    select.add_argument("expected_revision")
    rollback = commands.add_parser("plan-rollback")
    rollback.add_argument("current", type=Path)
    rollback.add_argument("known_good", type=Path)
    rollback.add_argument("expected_current")
    rollback.add_argument("expected_target")
    args = parser.parse_args()

    if args.command == "from-archives":
        result = release_from_archives(args.directory, args.revision)
    elif args.command == "select":
        result = load_release(args.manifest)
        check(result["revision"] == args.expected_revision, "release revision mismatch")
    else:
        current = load_release(args.current)
        known_good = load_release(args.known_good)
        check(current["revision"] == args.expected_current, "current release revision mismatch")
        check(known_good["revision"] == args.expected_target, "rollback target revision mismatch")
        check(current["revision"] != known_good["revision"], "rollback target is the current release")
        result = {"environment": "development", "action": "plan-rollback",
                  "current_revision": current["revision"], "target": known_good}
    print(json.dumps(result, indent=2, sort_keys=True))


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, TypeError, AttributeError, KeyError, tarfile.TarError) as error:
        sys.exit(f"Release validation failed: {error}")

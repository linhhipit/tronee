"""Check Product paths and blobs in the Git index."""
import argparse
import os
import posixpath
import re
import subprocess
import sys
from pathlib import Path, PurePosixPath

REQUIRED_DOCS = {
    "docs/business-flow.md",
    "docs/database/tronee-mvp-schema.md",
    "docs/engineering/code-organization.md",
    "docs/engineering/development-workflow.md",
    "docs/engineering/tech-stack.md",
}
RESTRICTED_COMPONENTS = {
    ".agents", ".antigravity", ".claude", ".codex", ".gemini", ".orca",
    "node_modules", ".expo", "playwright-report", "test-results", "skills",
}
RESTRICTED_NAMES = {"agents.md", "claude.md", "gemini.md", "skill.md", "soul.md", ".mcp.json"}
CUSTODY_NAMES = {"transcript", "transcripts", "evidence", "checkpoint", "checkpoints"}
CUSTODY_COMPONENT = re.compile(r"(?:^|[-._])(?:" + "|".join(sorted(CUSTODY_NAMES)) + r")(?:$|[-._])")
KEY_SUFFIXES = {".key", ".pem", ".pfx", ".p12", ".keystore", ".jks", ".mobileprovision"}
SENSITIVE = re.compile(
    rb"-----BEGIN (?:[A-Z0-9 ]+ )?PRIVATE KEY-----"
    rb"|gh[pousr]_[A-Za-z0-9]{32,}|github_pat_[A-Za-z0-9_]{45,}"
    rb"|(?:AKIA|ASIA)[A-Z0-9]{16}|glpat-[A-Za-z0-9_-]{20,}"
    rb"|xox[baprs]-[A-Za-z0-9-]{10,}|(?:sk|rk)_live_[A-Za-z0-9]{16,}"
)


def git(*args, cwd=None):
    return subprocess.run(["git", *args], cwd=cwd, capture_output=True, check=True).stdout


def restricted_path(path):
    return (
        path.name in RESTRICTED_NAMES
        or not RESTRICTED_COMPONENTS.isdisjoint(path.parts)
        or any(CUSTODY_COMPONENT.search(part) for part in path.parts)
        or (path.name.startswith(".env") and path.name != ".env.example")
        or not KEY_SUFFIXES.isdisjoint(path.suffixes)
    )


def check_index():
    root = os.fsdecode(git("rev-parse", "--show-toplevel").rstrip(b"\n"))
    tracked = {}
    failures = []
    for entry in git("ls-files", "-z", "--stage", cwd=root).split(b"\0"):
        if not entry:
            continue
        metadata, raw_path = entry.split(b"\t", 1)
        mode, oid, stage = metadata.split()
        path = os.fsdecode(raw_path)
        if stage != b"0":
            failures.append("Resolve unmerged entries before checking the index.")
        else:
            tracked[path] = (mode, oid.decode("ascii"))

    failures.extend(f"Missing required document: {path}" for path in sorted(REQUIRED_DOCS - tracked.keys()))
    for path, (mode, oid) in sorted(tracked.items()):
        if SENSITIVE.search(os.fsencode(path)):
            failures.append("Possible credential in a staged path [path withheld].")
            continue
        display = ascii(path)
        if restricted_path(PurePosixPath(path.lower())):
            failures.append(f"Restricted repository path: {display}")
            continue
        if mode == b"120000":
            failures.append(f"Restricted staged symlink: {display}")
            continue
        if mode == b"160000":  # A gitlink points to a commit, with no blob in this index.
            continue
        blob = git("cat-file", "blob", oid, cwd=root)
        if SENSITIVE.search(blob):
            failures.append(f"Possible credential in {display}")
        if path in REQUIRED_DOCS or path == "README.md":
            for link in re.findall(r"\]\(([^) #]+)(?:#[^)]*)?\)", blob.decode("utf-8")):
                target = posixpath.normpath(posixpath.join(posixpath.dirname(path), link))
                if ":" not in link and target not in tracked and not any(
                    item.startswith(target + "/") for item in tracked
                ):
                    failures.append(f"Unresolved relative link in {display}")

    if failures:
        print("\n".join(dict.fromkeys(failures)), file=sys.stderr)
        return 1
    print(f"Repository path and staged-content checks passed for {len(tracked)} files.")
    return 0


def install_local_excludes():
    def case_insensitive(pattern):
        return "".join(f"[{c.lower()}{c.upper()}]" if c.isalpha() else c for c in pattern)

    patterns = RESTRICTED_COMPONENTS | RESTRICTED_NAMES | {"*" + suffix for suffix in KEY_SUFFIXES}
    for name in CUSTODY_NAMES:
        for prefix in ("", "*[-._]"):
            for suffix in ("", "[-._]*"):
                patterns.add(prefix + name + suffix)
    rules = [case_insensitive(pattern).encode("ascii") for pattern in sorted(patterns)]
    exclude = Path(os.fsdecode(git("rev-parse", "--path-format=absolute", "--git-path", "info/exclude").rstrip(b"\n")))
    existing = set(exclude.read_bytes().splitlines()) if exclude.exists() else set()
    missing = [rule for rule in rules if rule not in existing]
    if missing:
        exclude.parent.mkdir(parents=True, exist_ok=True)
        with exclude.open("ab") as stream:
            stream.write(b"\n# Tronee local exclusions\n" + b"\n".join(missing) + b"\n")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--install-local-excludes", action="store_true")
    try:
        if parser.parse_args().install_local_excludes:
            install_local_excludes()
            return 0
        return check_index()
    except (OSError, subprocess.CalledProcessError, UnicodeError):
        print("Could not read or update the Git repository checks.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())

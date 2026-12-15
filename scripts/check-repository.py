"""Check tracked/staged files without printing sensitive content."""
import re
import subprocess
import sys
from pathlib import Path, PurePosixPath

required_docs = {
    "docs/business-flow.md",
    "docs/database/tronee-mvp-schema.md",
    "docs/engineering/code-organization.md",
    "docs/engineering/development-workflow.md",
    "docs/engineering/tech-stack.md",
}
excluded_dirs = {".agents", ".antigravity", ".claude", ".codex", ".gemini", ".orca",
                 "node_modules", ".expo", "playwright-report", "test-results"}
excluded_names = {"AGENTS.md", "CLAUDE.md", "GEMINI.md", "SKILL.md", ".mcp.json"}
sensitive = re.compile(rb"-----BEGIN (?:[A-Z0-9 ]+ )?PRIVATE KEY-----|gh[pousr]_[A-Za-z0-9]{32,}|github_pat_[A-Za-z0-9_]{45,}|AKIA[A-Z0-9]{16}")

tracked = subprocess.check_output(["git", "ls-files", "-z", "--cached"]).decode().split("\0")
tracked = {path for path in tracked if path}
failures = [f"Missing required document: {path}" for path in sorted(required_docs - tracked)]
for path in sorted(tracked):
    item = PurePosixPath(path)
    if (item.name in excluded_names or excluded_dirs.intersection(item.parts)
            or (item.name.startswith(".env") and item.name != ".env.example")
            or item.suffix in {".key", ".pem", ".pfx", ".p12", ".keystore", ".jks"}):
        failures.append(f"Restricted repository path: {path}")
        continue
    content = subprocess.run(["git", "show", f":{path}"], capture_output=True, check=True).stdout
    if sensitive.search(content):
        failures.append(f"Possible credential in {path}")
for path in sorted(required_docs | {"README.md"}):
    if path not in tracked:
        continue
    content = subprocess.run(["git", "show", f":{path}"], capture_output=True, check=True).stdout.decode()
    for link in re.findall(r"\]\(([^) #]+)(?:#[^)]*)?\)", content):
        if ":" not in link and not (Path(path).parent / link).exists():
            failures.append(f"Unresolved relative link in {path}: {link}")
if failures:
    print("\n".join(failures), file=sys.stderr)
    sys.exit(1)
print(f"Repository path and staged-content checks passed for {len(tracked)} files.")

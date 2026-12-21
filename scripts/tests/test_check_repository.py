import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


CHECKER = Path(__file__).resolve().parents[1] / "check-repository.py"
REQUIRED_DOCS = (
    "docs/business-flow.md",
    "docs/database/tronee-mvp-schema.md",
    "docs/engineering/code-organization.md",
    "docs/engineering/development-workflow.md",
    "docs/engineering/tech-stack.md",
)


class RepositoryChecks(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.repo = Path(directory.name)
        self.git("init", "--quiet")
        for name in REQUIRED_DOCS:
            path = self.repo / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("# Test document\n", encoding="utf-8")
        self.git("add", "docs")

    def git(self, *args):
        subprocess.run(["git", *args], cwd=self.repo, check=True, capture_output=True)

    def check(self, cwd):
        return subprocess.run(
            [sys.executable, str(CHECKER)], cwd=cwd, capture_output=True, text=True
        )

    def test_rejects_key_suffixes_before_final_suffix(self):
        paths = ("server.key.txt", "cert.pem.bak")
        for name in paths:
            (self.repo / name).write_text("fixture\n", encoding="utf-8")
        self.git("add", "-f", "--", *paths)

        result = self.check(self.repo)
        self.assertEqual(result.returncode, 1, result.stderr)
        for name in paths:
            self.assertIn(f"Restricted repository path: {name!r}", result.stderr)

    def test_rejects_a_staged_symlink_at_an_ordinary_path(self):
        name = "reference.txt"
        (self.repo / name).symlink_to("docs/business-flow.md")
        self.git("add", "--", name)

        result = self.check(self.repo)
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn(f"Restricted staged symlink: {name!r}", result.stderr)

    def test_checks_the_entire_index_from_a_subdirectory(self):
        nested = self.repo / "docs" / "database"
        root = self.check(self.repo)
        subdirectory = self.check(nested)
        self.assertEqual(root.returncode, 0, root.stderr)
        self.assertEqual(subdirectory.returncode, 0, subdirectory.stderr)
        self.assertEqual(subdirectory.stdout, root.stdout)

        (self.repo / "server.key.txt").write_text("fixture\n", encoding="utf-8")
        self.git("add", "-f", "--", "server.key.txt")
        blocked = self.check(nested)
        self.assertEqual(blocked.returncode, 1, blocked.stderr)
        self.assertIn("Restricted repository path: 'server.key.txt'", blocked.stderr)


if __name__ == "__main__":
    unittest.main()

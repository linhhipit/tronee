"""Check runner context placement in a workflow with Python 3 and PyYAML."""

import argparse
from pathlib import Path
import re
import sys

import yaml

EXPRESSIONS = re.compile(r"\$\{\{(.*?)\}\}", re.DOTALL)
# Tokenize quoted strings as well, so text such as 'runner.temp' is ignored.
CONTEXT = re.compile(
    r"'(?:[^']|'')*'|(?<![\w.-])runner\s*(?=\.|\[)",
    re.IGNORECASE,
)


def invalid_keys(env):
    if not isinstance(env, dict):
        raise ValueError("env must be a mapping")
    for key, value in env.items():
        if any(
            not token.group().startswith("'")
            for expression in EXPRESSIONS.finditer(value)
            for token in CONTEXT.finditer(expression.group(1))
        ):
            yield key


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "workflow", type=Path, nargs="?", default=Path(".github/workflows/ci.yml")
    )
    path = parser.parse_args().workflow
    try:
        document = yaml.load(path.read_text(encoding="utf-8"), Loader=yaml.BaseLoader)
        if not isinstance(document, dict) or not isinstance(document.get("jobs"), dict):
            raise ValueError("workflow must have a jobs mapping")
        scopes = [("env", document.get("env", {}))]
        for name, job in document["jobs"].items():
            if not isinstance(job, dict):
                raise ValueError(f"jobs.{name} must be a mapping")
            scopes.append((f"jobs.{name}.env", job.get("env", {})))
        errors = [
            f"{scope}.{key}: runner context is unavailable in this env scope"
            for scope, env in scopes
            for key in invalid_keys(env)
        ]
    except (OSError, ValueError, TypeError, yaml.YAMLError) as error:
        print(f"{path}: {error}", file=sys.stderr)
        return 1

    if errors:
        for error in errors:
            print(f"{path}: {error}", file=sys.stderr)
        return 1
    print(f"{path}: workflow and job env runner context check passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())

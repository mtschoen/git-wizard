"""Shared pin/report-only and docs-only detection and destructive CI checkout verification."""

import argparse
import os
import subprocess
from pathlib import Path

EARLY_EXIT_PATHS = frozenset({".aislop/fork-commit", "TEST-REPORT.md"})
# Everything the ci/test_*.py contracts read or run: the ci, scripts and tools trees, the
# workflows and previews they parse, the docs and instructions they cross-check, and the
# solution, project, lock and SDK-pin files they copy. A path outside this list cannot change
# them. Every spelling here is lowercase and compared against the case-folded path, because a
# Windows checkout resolves a differently cased path to the same file. Case folding, not
# lowercasing, because the consumer's Windows glob also matches folded spellings such as
# U+017F (long s) in a project suffix.
CONTRACT_INPUT_PREFIXES = (
    "ci/",
    "scripts/",
    "tools/",
    ".gitea/workflows/",
    ".preview/",
    ".aislop/",
    "docs/",
)
CONTRACT_INPUT_FILES = frozenset(
    {
        "agents.md",
        ".gitignore",
        "test-report.md",
        "directory.build.props",
        "git-wizard.slnx",
        "global.json",
    }
)
CONTRACT_INPUT_NAMES = frozenset({"packages.lock.json", ".gitattributes"})
# A pull request whose whole diff is prose that no build, test, lint or packaging step reads skips
# the heavy steps (docs/ci-and-release.md, Docs-only pull requests). A fixed list, compared
# against the case-folded path: root prose files, one template, and markdown under the prefixes
# below. Docs pages, AGENTS.md and TEST-REPORT.md are read by AgentInstructionsTests and the
# contract tests, so they are deliberately absent (test_checkout pins the two lists disjoint).
DOCS_ONLY_FILES = frozenset({"readme.md", "plan.md", "claude.md", "license.txt"})
DOCS_ONLY_EXACT = frozenset({".gitea/pull_request_template.md"})
DOCS_ONLY_MARKDOWN_PREFIXES = (".agents/rules/", "skills-dev/")


def git(*arguments):
    return subprocess.run(
        ["git", *arguments],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="surrogateescape",
        check=False,
    )


def project_entry(path):
    """True for a depth-one project file or anything under a depth-one `*.csproj` name."""
    segments = path.split("/")
    return len(segments) > 1 and segments[1].endswith(".csproj")


def contracts_input(path):
    path = path.casefold()
    name = path.rsplit("/", 1)[-1]
    return (
        path.startswith(CONTRACT_INPUT_PREFIXES)
        or path in CONTRACT_INPUT_FILES
        or name in CONTRACT_INPUT_NAMES
        or project_entry(path)
    )


def docs_only_path(path):
    path = path.casefold()
    return (
        path in DOCS_ONLY_FILES
        or path in DOCS_ONLY_EXACT
        or (path.startswith(DOCS_ONLY_MARKDOWN_PREFIXES) and path.endswith(".md"))
    )


def docs_only(paths):
    """True only for a pull request with a successfully computed, nonempty, all-prose diff."""
    return (
        os.environ.get("GITHUB_EVENT_NAME") == "pull_request"
        and paths is not None
        and bool(paths)
        and all(docs_only_path(path) for path in paths)
    )


def run_contracts(paths):
    """False only for a successfully computed, nonempty list with no contract input."""
    return paths is None or not paths or any(contracts_input(path) for path in paths)


def changed_paths():
    """Changed paths for the event, or None when they cannot be computed."""
    event = os.environ.get("GITHUB_EVENT_NAME")
    base = os.environ.get("GITHUB_BASE_REF")
    before = os.environ.get("EVENT_BEFORE")
    after = os.environ.get("EVENT_AFTER")
    if event == "pull_request" and base:
        # The comparison is against the fetched base tip, not the PR merge base, so base-side
        # changes absent from the PR itself can conservatively select the contracts.
        reference, comparison = base, ("FETCH_HEAD", "HEAD")
    elif event == "push" and before and before != "0" * 40 and after:
        reference, comparison = before, (before, after)
    else:
        return None
    if git("fetch", "--depth=1", "origin", reference).returncode:
        print("Changed-file fetch failed; running all gates.")
        return None
    changed = git("diff", "--name-only", "--no-renames", "-z", *comparison)
    print(ascii(changed.stdout))
    if changed.returncode:
        return None
    return [path for path in changed.stdout.split("\0") if path]


def pin_only():
    return only_early_exit(changed_paths())


def only_early_exit(paths):
    return paths is not None and len(paths) == 1 and paths[0] in EARLY_EXIT_PATHS


def clean_tree():
    cleaned = git("clean", "-ffxd")
    print(cleaned.stdout)
    if cleaned.returncode:
        print("::error::git clean failed: " + cleaned.stderr)
        return 1
    status = git("status", "--porcelain")
    if status.returncode or status.stdout:
        print(
            "::error::Checkout cleanliness is unverified or dirty: "
            + status.stdout
            + status.stderr
        )
        return 1
    print("git clean -ffxd left a clean tree.")
    return 0


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation", choices=("pin-only", "clean"))
    arguments = parser.parse_args()
    if arguments.operation == "clean":
        return clean_tree()
    with Path(os.environ["GITHUB_OUTPUT"]).open("a", encoding="utf-8") as output:
        paths = changed_paths()
        early_exit = only_early_exit(paths)
        output.write(f"pin_only={str(early_exit).lower()}\n")
        output.write(f"skip_gates={str(early_exit or docs_only(paths)).lower()}\n")
        output.write(f"run_contracts={str(run_contracts(paths)).lower()}\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

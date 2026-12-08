"""Shared pin/report-only and docs-only detection and destructive CI checkout verification."""

import argparse
import os
import subprocess
from pathlib import Path

REPORT_PATH = "TEST-REPORT.md"
EARLY_EXIT_PATHS = frozenset({".aislop/fork-commit", REPORT_PATH})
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
        ".editorconfig",
        ".gitignore",
        "test-report.md",
        "directory.build.props",
        "directory.build.targets",
        "git-wizard.slnx",
        "gitwizardtests/bannedsymbols.txt",
        "global.json",
    }
)
CONTRACT_INPUT_NAMES = frozenset({"packages.lock.json", ".gitattributes"})
# Prose candidates for skipping heavy test-job steps on pull requests. Contract inputs take
# precedence even under these prefixes. The separate aislop gate still lints prose.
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
    return not contracts_input(path) and (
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


def fetch_pull_request_comparison(base):
    """Fetch the base with full history so the merge base is reachable; None if it is not."""
    shallow = git("rev-parse", "--is-shallow-repository")
    if shallow.returncode:
        return None
    deepen = ("--unshallow",) if shallow.stdout.strip() == "true" else ()
    if git("fetch", "--no-tags", *deepen, "origin", base).returncode:
        return None
    merge_base = git("merge-base", "FETCH_HEAD", "HEAD")
    if merge_base.returncode or not merge_base.stdout.strip():
        return None
    return (merge_base.stdout.strip(), "HEAD")


def changed_paths():
    """Changed paths for the event, or None when they cannot be computed."""
    event = os.environ.get("GITHUB_EVENT_NAME")
    base = os.environ.get("GITHUB_BASE_REF")
    before = os.environ.get("EVENT_BEFORE")
    after = os.environ.get("EVENT_AFTER")
    if event == "pull_request" and base:
        # The pull request's own changes are the diff from its merge base, so base-side
        # changes that landed after the branch was cut never select the contracts.
        comparison = fetch_pull_request_comparison(base)
        if comparison is None:
            print("Merge base unavailable; running all gates.")
            return None
    elif event == "push" and before and before != "0" * 40 and after:
        if git("fetch", "--depth=1", "origin", before).returncode:
            print("Changed-file fetch failed; running all gates.")
            return None
        comparison = (before, after)
    else:
        return None
    changed = git("diff", "--name-only", "--no-renames", "-z", *comparison)
    print(ascii(changed.stdout))
    if changed.returncode:
        return None
    return [path for path in changed.stdout.split("\0") if path]


def pin_only():
    return only_early_exit(changed_paths())


def only_early_exit(paths):
    """A report-only diff on any event, or a scanner-pin-only diff on a pull request.

    Pushes to main and the merge train exercise the combined tree, so a pin-only push
    runs build and tests; only the generated report skips them (publication loop guard).
    """
    if paths is None or len(paths) != 1 or paths[0] not in EARLY_EXIT_PATHS:
        return False
    return (
        paths[0] == REPORT_PATH or os.environ.get("GITHUB_EVENT_NAME") == "pull_request"
    )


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

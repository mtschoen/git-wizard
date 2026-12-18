"""Find an earlier run that already verified a main push's exact tree, failing open.

On a push to main, the newest completed `ci.yml` pull request or merge-train run whose
commit has a byte-identical tree to `HEAD^{tree}` is the matched run. It is reused only
when it succeeded with both test jobs, its requested test artifacts are present
and unexpired, and the newest completed merge-train `aislop.yml` run on the same commit succeeded
with its quality gate. Every other outcome, including any API, git or download error,
writes an empty `run_id` so the workflow runs every gate as before.
"""

import argparse
import io
import json
import os
import shutil
import subprocess
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from dataclasses import dataclass
from pathlib import Path

RUN_PAGE_SIZE = 50
RUN_PAGE_LIMIT = 4
MERGE_TRAIN_PREFIX = "pr-crew/merge-train/"
CI_WORKFLOW = "ci.yml"
AISLOP_WORKFLOW = "aislop.yml"
CI_JOBS = (
    "Build + Test (Linux, cross-platform projects)",
    "Build + Test (Windows, full solution)",
)
AISLOP_JOBS = ("quality-gate",)
REQUIRED_ARTIFACTS = (
    "test-results-linux",
    "coverage-cobertura",
    "test-results-windows",
    "coverage-cobertura-windows",
)
ARTIFACT_CONTENT = {
    "test-results": ".trx",
    "coverage-cobertura": "coverage.cobertura.xml",
}
FAILURES = (
    urllib.error.URLError,
    OSError,
    ValueError,
    KeyError,
    TypeError,
    zipfile.BadZipFile,
)


class VerifiedTreeRefusal(Exception):
    """A matched run that cannot be trusted; the message says why."""


@dataclass(frozen=True)
class VerifiedRun:
    run_id: int
    commit: str
    artifacts: dict


class ForgeClient:
    """Read-only Gitea REST client for one repository."""

    def __init__(self, server, repository, token):
        self._base = f"{server}/api/v1/repos/{repository}/"
        self._token = token

    def _open(self, path, query=None):
        address = self._base + path
        if query:
            address += "?" + urllib.parse.urlencode(query)
        request = urllib.request.Request(
            address, headers={"Authorization": f"token {self._token}"}
        )
        with urllib.request.urlopen(request, timeout=60) as response:
            return response.read()

    def get(self, path, query=None):
        return json.loads(self._open(path, query))

    def download(self, artifact_id):
        return self._open(f"actions/artifacts/{artifact_id}/zip")


def workflow_file(run):
    return run["path"].split("@", 1)[0]


def tested_before_landing(run):
    """Pull request and merge-train runs test a tree before it reaches main."""
    return run["event"] == "pull_request" or tested_on_merge_train(run)


def tested_on_merge_train(run):
    branch = run.get("head_branch") or ""
    return run["event"] == "push" and branch.startswith(MERGE_TRAIN_PREFIX)


def candidate_runs(runs, workflow, predicate=tested_before_landing):
    """Completed pre-landing runs of one workflow, newest first."""
    selected = [
        run
        for run in runs
        if workflow_file(run) == workflow
        and run["status"] == "completed"
        and predicate(run)
    ]
    return sorted(selected, key=lambda run: run["id"], reverse=True)


def recent_runs(client):
    runs = []
    for page in range(1, RUN_PAGE_LIMIT + 1):
        batch = client.get("actions/runs", {"page": page, "limit": RUN_PAGE_SIZE})
        runs.extend(batch["workflow_runs"])
        if len(batch["workflow_runs"]) < RUN_PAGE_SIZE:
            break
    return runs


def commit_tree(client, commit):
    query = {"stat": "false", "verification": "false", "files": "false"}
    return client.get(f"git/commits/{commit}", query)["commit"]["tree"]["sha"]


def require_jobs(client, run, names):
    jobs = client.get(f"actions/runs/{run['id']}/jobs", {"limit": RUN_PAGE_SIZE})
    conclusions = {}
    for job in jobs["jobs"]:
        conclusions.setdefault(job["name"], []).append(job["conclusion"])
    for name in names:
        if conclusions.get(name) != ["success"]:
            raise VerifiedTreeRefusal(
                f"run {run['id']} job '{name}' concluded {conclusions.get(name)}"
            )


def require_success(run):
    if run["conclusion"] != "success":
        raise VerifiedTreeRefusal(
            f"{workflow_file(run)} run {run['id']} concluded {run['conclusion']}"
        )


def required_artifacts(client, run, names):
    if not names:
        return {}
    listed = client.get(f"actions/runs/{run['id']}/artifacts")["artifacts"]
    artifacts = {}
    for name in names:
        matches = [artifact for artifact in listed if artifact["name"] == name]
        if len(matches) != 1:
            raise VerifiedTreeRefusal(
                f"run {run['id']} has {len(matches)} '{name}' artifacts, not one"
            )
        if matches[0]["expired"]:
            raise VerifiedTreeRefusal(f"run {run['id']} artifact '{name}' expired")
        artifacts[name] = matches[0]["id"]
    return artifacts


def require_aislop(client, commit):
    runs = client.get("actions/runs", {"head_sha": commit, "limit": RUN_PAGE_SIZE})[
        "workflow_runs"
    ]
    aislop = candidate_runs(runs, AISLOP_WORKFLOW, predicate=tested_on_merge_train)
    if not aislop:
        raise VerifiedTreeRefusal(
            f"commit {commit} has no completed merge-train aislop run"
        )
    require_success(aislop[0])
    require_jobs(client, aislop[0], AISLOP_JOBS)
    return aislop[0]["id"]


def verify(client, run, names):
    require_success(run)
    require_jobs(client, run, CI_JOBS)
    artifacts = required_artifacts(client, run, names)
    aislop_run = require_aislop(client, run["head_sha"])
    print(f"aislop run {aislop_run} passed the quality gate on the same commit.")
    return VerifiedRun(run["id"], run["head_sha"], artifacts)


def find_verified_run(client, tree, names):
    """The verified run for `tree`; VerifiedTreeRefusal says why there is none."""
    examined = set()
    for run in candidate_runs(recent_runs(client), CI_WORKFLOW):
        commit = run["head_sha"]
        if commit in examined:
            continue
        examined.add(commit)
        if commit_tree(client, commit) != tree:
            continue
        print(
            f"ci.yml run {run['id']} ({run['event']}) tested commit {commit}, whose tree is {tree}."
        )
        return verify(client, run, names)
    raise VerifiedTreeRefusal(
        f"no pull request or merge-train ci.yml run among the {len(examined)} commits"
        f" in the newest {RUN_PAGE_LIMIT * RUN_PAGE_SIZE} runs tested tree {tree}"
    )


def expected_suffix(name):
    return next(
        suffix for prefix, suffix in ARTIFACT_CONTENT.items() if name.startswith(prefix)
    )


def downloaded_archives(client, verified, names):
    """Every requested archive, checked before anything is written to disk."""
    archives = {}
    for name in names:
        archive = zipfile.ZipFile(io.BytesIO(client.download(verified.artifacts[name])))
        if archive.testzip() is not None or not any(
            member.endswith(expected_suffix(name)) for member in archive.namelist()
        ):
            raise VerifiedTreeRefusal(
                f"artifact '{name}' has no intact {expected_suffix(name)} file"
            )
        archives[name] = archive
    return archives


def extract_artifacts(client, verified, names, destination):
    archives = downloaded_archives(client, verified, names)
    try:
        for name in names:
            archive = archives[name]
            archive.extractall(destination / name)
            print(
                f"Extracted artifact '{name}' from run {verified.run_id} into {destination / name}."
            )
    except OSError:
        # A partial extraction must not reach the full run's TestResults upload globs.
        shutil.rmtree(destination, ignore_errors=True)
        raise


def head_tree():
    result = subprocess.run(
        ["git", "rev-parse", "HEAD^{tree}"],
        capture_output=True,
        text=True,
        check=False,
    )
    if result.returncode:
        raise ValueError("git rev-parse HEAD^{tree} failed: " + result.stderr.strip())
    return result.stdout.strip()


def lookup(client, names, destination):
    """(reused run, None), or (None, why nothing is reused). Any failure means no reuse."""
    try:
        verified = find_verified_run(client, head_tree(), names)
        extract_artifacts(client, verified, names, destination)
    except VerifiedTreeRefusal as refusal:
        return None, str(refusal)
    except FAILURES as error:
        return None, f"lookup failed ({type(error).__name__}: {error})"
    return verified, None


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--download", nargs="*", default=[], choices=REQUIRED_ARTIFACTS)
    parser.add_argument(
        "--destination", type=Path, default=Path("TestResults/verified")
    )
    arguments = parser.parse_args(argv)
    verified, reason = None, None
    if (
        os.environ.get("GITHUB_EVENT_NAME") != "push"
        or os.environ.get("GITHUB_REF") != "refs/heads/main"
    ):
        reason = "not a push to main"
    elif not os.environ.get("VERIFIED_TREE_TOKEN"):
        reason = "VERIFIED_TREE_TOKEN is empty"
    else:
        client = ForgeClient(
            os.environ["GITHUB_SERVER_URL"],
            os.environ["GITHUB_REPOSITORY"],
            os.environ["VERIFIED_TREE_TOKEN"],
        )
        verified, reason = lookup(client, arguments.download, arguments.destination)
    if verified is None:
        print(f"Not reusing an earlier run: {reason}. Every gate runs on this commit.")
    else:
        print(
            f"Reusing run {verified.run_id}: commit {verified.commit} has this commit's exact"
            " tree and passed ci.yml and aislop.yml, so the gates are skipped here."
        )
    with Path(os.environ["GITHUB_OUTPUT"]).open("a", encoding="utf-8") as output:
        output.write(f"run_id={verified.run_id if verified else ''}\n")
        output.write(f"commit={verified.commit if verified else ''}\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

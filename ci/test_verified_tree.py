"""Verified-tree reuse skips gates only on proven evidence and fails open otherwise."""

import io
import os
import subprocess
import tempfile
import unittest
import urllib.error
import zipfile
from contextlib import redirect_stdout
from pathlib import Path
from unittest.mock import patch

import verified_tree

ROOT = Path(__file__).resolve().parents[1]
TREE = "1" * 40
OTHER_TREE = "2" * 40
COMMIT = "c" * 40
LINUX_JOB, WINDOWS_JOB = verified_tree.CI_JOBS
TRAIN = {"event": "push", "head_branch": "pr-crew/merge-train/1"}


def archive(*members):
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as contents:
        for member in members:
            contents.writestr(member, "<content/>")
    return buffer.getvalue()


ARCHIVES = {
    "test-results-linux": archive("test-a/TestResults.trx"),
    "coverage-cobertura": archive("test-a/guid/coverage.cobertura.xml"),
    "test-results-windows": archive("test-b/TestResults.trx"),
    "coverage-cobertura-windows": archive("test-b/guid/coverage.cobertura.xml"),
}


class FakeForge:
    """Answers the Gitea REST paths the lookup reads; no network."""

    def __init__(self):
        self.runs = []
        self.trees = {}
        self.jobs = {}
        self.artifacts = {}
        self.archives = {}
        self.failing = set()

    def add_commit(self, commit, tree, ci_id, **ci):
        self.trees[commit] = tree
        self.add_run(
            ci_id - 1, "aislop.yml", commit, ["quality-gate"],
            path="aislop.yml@refs/heads/pr-crew/merge-train/1", **TRAIN,
        )
        self.add_run(ci_id, "ci.yml", commit, [LINUX_JOB, WINDOWS_JOB], **ci)
        listed = []
        for offset, (name, content) in enumerate(ARCHIVES.items()):
            artifact_id = ci_id * 10 + offset
            self.archives[artifact_id] = content
            listed.append({"id": artifact_id, "name": name, "expired": False})
        self.artifacts[ci_id] = listed

    def add_run(self, run_id, workflow, commit, jobs, **fields):
        run = {
            "id": run_id,
            "path": f"{workflow}@refs/pull/1/head",
            "event": "pull_request",
            "head_branch": None,
            "head_sha": commit,
            "status": "completed",
            "conclusion": "success",
        } | fields
        self.runs.append(run)
        self.jobs[run_id] = [{"name": name, "conclusion": "success"} for name in jobs]
        return run

    def get(self, path, query=None):
        if path in self.failing:
            raise urllib.error.URLError(f"{path} unreachable")
        query = query or {}
        if path == "actions/runs":
            if "head_sha" in query:
                runs = [
                    run for run in self.runs if run["head_sha"] == query["head_sha"]
                ]
                return {"workflow_runs": runs}
            start = (query["page"] - 1) * query["limit"]
            return {"workflow_runs": self.runs[start : start + query["limit"]]}
        if path.startswith("git/commits/"):
            return {"commit": {"tree": {"sha": self.trees[path.rsplit("/", 1)[1]]}}}
        run_id = int(path.split("/")[2])
        if path.endswith("/jobs"):
            return {"jobs": self.jobs[run_id]}
        return {"artifacts": self.artifacts[run_id]}

    def download(self, artifact_id):
        if "download" in self.failing:
            raise urllib.error.URLError("download refused")
        return self.archives[artifact_id]


class VerifiedTreeTests(unittest.TestCase):
    def setUp(self):
        self.forge = FakeForge()
        self.forge.add_commit(COMMIT, TREE, 101)
        self.destination = (
            Path(self.enterContext(tempfile.TemporaryDirectory())) / "verified"
        )
        self.enterContext(patch.object(verified_tree, "head_tree", return_value=TREE))
        self.enterContext(redirect_stdout(io.StringIO()))

    def lookup(self, names=("test-results-linux", "coverage-cobertura")):
        verified, reason = verified_tree.lookup(
            self.forge, list(names), self.destination
        )
        self.assertEqual(verified is None, bool(reason))
        return verified

    def assert_no_reuse(self):
        self.assertIsNone(self.lookup())
        self.assertFalse(self.destination.exists())

    def test_exact_tree_match_reuses_and_extracts_requested_artifacts(self):
        self.forge.add_run(102, "aislop.yml", COMMIT, [], conclusion="failure")
        verified = self.lookup()
        self.assertIsNotNone(verified)
        self.assertEqual((101, COMMIT), (verified.run_id, verified.commit))
        self.assertTrue(
            (self.destination / "test-results-linux/test-a/TestResults.trx").is_file()
        )
        self.assertTrue(
            (
                self.destination
                / "coverage-cobertura/test-a/guid/coverage.cobertura.xml"
            ).is_file()
        )
        self.assertFalse((self.destination / "test-results-windows").exists())

    def test_only_merge_train_aislop_runs_allow_reuse(self):
        for event, branch, ci_fields in (
            ("pull_request", None, {}),
            ("pull_request", None, TRAIN),
            ("push", "main", TRAIN),
            ("schedule", "main", TRAIN),
            ("workflow_dispatch", "main", TRAIN),
        ):
            with self.subTest(event=event, branch=branch, ci=ci_fields):
                self.forge.runs[0].update(event=event, head_branch=branch)
                self.forge.runs[1].update(**ci_fields)
                self.assertIsNone(self.lookup(()))

    def test_report_only_difference_is_a_different_tree(self):
        with tempfile.TemporaryDirectory() as directory:

            def tree_with_report(text):
                Path(directory, "TEST-REPORT.md").write_text(text, encoding="utf-8")
                for arguments in (["add", "-A"], ["write-tree"]):
                    result = subprocess.run(
                        ["git", "-C", directory, *arguments],
                        capture_output=True,
                        text=True,
                        check=True,
                    )
                return result.stdout.strip()

            subprocess.run(["git", "init", "-q", directory], check=True)
            Path(directory, "README.md").write_text("same\n", encoding="utf-8")
            tested_tree = tree_with_report("first\n")
            main_tree = tree_with_report("second\n")
        self.assertNotEqual(tested_tree, main_tree)
        self.forge.trees[COMMIT] = tested_tree
        with patch.object(verified_tree, "head_tree", return_value=main_tree):
            self.assert_no_reuse()

    def test_failed_or_partial_matched_run_is_not_reused(self):
        for change in (
            lambda forge: forge.runs[1].update(conclusion="failure"),
            lambda forge: forge.jobs[101][1].update(conclusion="skipped"),
            lambda forge: forge.jobs[101].pop(),
            lambda forge: forge.runs[0].update(conclusion="failure"),
            lambda forge: forge.jobs[100][0].update(conclusion="cancelled"),
            lambda forge: forge.runs.pop(0),
            lambda forge: forge.add_run(
                105, "aislop.yml", COMMIT, [], conclusion="failure", **TRAIN
            ),
            lambda forge: forge.add_run(105, "aislop.yml", COMMIT, [], **TRAIN),
            lambda forge: forge.add_run(
                105, "ci.yml", COMMIT, [], conclusion="failure"
            ),
        ):
            with self.subTest(change=change):
                self.setUp()
                change(self.forge)
                self.assert_no_reuse()

    def test_missing_expired_or_empty_artifact_is_not_reused(self):
        for change in (
            lambda forge: forge.artifacts[101].pop(1),
            lambda forge: forge.artifacts[101][0].update(expired=True),
            lambda forge: forge.artifacts[101].append(dict(forge.artifacts[101][0])),
            lambda forge: forge.archives.update({1011: archive("other.txt")}),
            lambda forge: forge.archives.update({1010: b"not a zip"}),
        ):
            with self.subTest(change=change):
                self.setUp()
                change(self.forge)
                self.assert_no_reuse()

    def test_missing_or_bad_unrequested_archive_allows_reuse_issue_1066(self):
        for names, change in (
            (("test-results-linux",), lambda forge: forge.artifacts[101].pop(1)),
            ((), lambda forge: forge.archives.update({1012: b"not a zip"})),
        ):
            with self.subTest(names=names):
                self.setUp()
                change(self.forge)
                self.assertIsNotNone(self.lookup(names))

    def test_api_or_download_error_is_not_reused(self):
        for failing in (
            "actions/runs",
            f"git/commits/{COMMIT}",
            "actions/runs/101/artifacts",
            "download",
        ):
            with self.subTest(failing=failing):
                self.setUp()
                self.forge.failing.add(failing)
                self.assert_no_reuse()
        self.setUp()
        with patch.object(verified_tree, "head_tree", side_effect=ValueError("no git")):
            self.assert_no_reuse()

    def test_two_candidate_runs_pick_the_newest_whatever_the_listing_order(self):
        self.forge.add_commit("d" * 40, TREE, 121)
        self.forge.add_commit("e" * 40, OTHER_TREE, 131)
        for order in (self.forge.runs[:], self.forge.runs[::-1]):
            with self.subTest(first=order[0]["id"]):
                self.forge.runs = order
                self.assertEqual(121, self.lookup().run_id)

    def test_only_pull_request_and_merge_train_runs_are_evidence(self):
        self.forge.add_commit("d" * 40, TREE, 121, event="push", head_branch="main")
        self.assertEqual(101, self.lookup().run_id)
        self.forge.add_commit(
            "e" * 40, TREE, 131, event="push", head_branch="pr-crew/merge-train/42"
        )
        self.assertEqual(131, self.lookup().run_id)

    def test_main_writes_outputs_and_never_looks_up_off_main(self):
        cases = (
            (
                {"GITHUB_EVENT_NAME": "push", "GITHUB_REF": "refs/heads/main"},
                f"run_id=101\ncommit={COMMIT}\n",
            ),
            (
                {"GITHUB_EVENT_NAME": "pull_request", "GITHUB_REF": "refs/pull/1/head"},
                "run_id=\ncommit=\n",
            ),
            (
                {
                    "GITHUB_EVENT_NAME": "push",
                    "GITHUB_REF": "refs/heads/pr-crew/merge-train/1",
                },
                "run_id=\ncommit=\n",
            ),
            (
                {"GITHUB_EVENT_NAME": "schedule", "GITHUB_REF": "refs/heads/main"},
                "run_id=\ncommit=\n",
            ),
            (
                {
                    "GITHUB_EVENT_NAME": "push",
                    "GITHUB_REF": "refs/heads/main",
                    "VERIFIED_TREE_TOKEN": "",
                },
                "run_id=\ncommit=\n",
            ),
        )
        for environment, expected in cases:
            output = self.destination.parent / "output"
            output.unlink(missing_ok=True)
            environment = {
                "VERIFIED_TREE_TOKEN": "token",
                "GITHUB_SERVER_URL": "https://forge.invalid",
                "GITHUB_REPOSITORY": "owner/repository",
                "GITHUB_OUTPUT": str(output),
            } | environment
            with (
                self.subTest(environment=environment),
                patch.dict(os.environ, environment),
                patch.object(
                    verified_tree, "ForgeClient", return_value=self.forge
                ) as client,
            ):
                self.assertEqual(
                    0, verified_tree.main(["--destination", str(self.destination)])
                )
                self.assertEqual(expected, output.read_text(encoding="utf-8"))
                self.assertEqual(expected.startswith("run_id=1"), client.called)

    def test_workflows_guard_gates_with_the_lookup_on_main_pushes(self):
        ci = (ROOT / ".gitea/workflows/ci.yml").read_text(encoding="utf-8")
        aislop = (ROOT / ".gitea/workflows/aislop.yml").read_text(encoding="utf-8")
        for source, command in (
            (
                ci,
                "python3 ci/verified_tree.py --download test-results-linux\n",
            ),
            (
                ci,
                "python ci/verified_tree.py --download test-results-windows\n",
            ),
            (aislop, "python ci/verified_tree.py\n"),
            (aislop, "python3 ci/verified_tree.py\n"),
        ):
            self.assertIn(command, source)
        for source, count in ((ci, 2), (aislop, 1)):
            lookups = [
                block
                for block in source.split("      - name: ")
                if "        id: verified\n" in block
            ]
            self.assertEqual(count, len(lookups))
            for block in lookups:
                self.assertIn(
                    "        if: github.event_name == 'push' && github.ref == 'refs/heads/main'",
                    block,
                )
                self.assertIn("        continue-on-error: true\n", block)
                self.assertIn(
                    "VERIFIED_TREE_TOKEN: ${{ secrets.CI_REPORT_TOKEN }}", block
                )
        self.assertIn("    runs-on: platform-agnostic-light\n", aislop)
        # Every aislop step after the lookup is guarded by it; the OS-specific
        # workspace steps add a runner.os clause to the same guard.
        aislop_steps = aislop.split("      - name: ")[1:]
        expected_aislop_guards = {
            "Ruff lint": "steps.verified.outputs.run_id == ''",
            "Validate aislop fork pin": "steps.verified.outputs.run_id == ''",
            "Put the baked Node on PATH (Linux)": "steps.verified.outputs.run_id == '' && runner.os != 'Windows'",
            "Setup MSBuild (Windows)": "steps.verified.outputs.run_id == '' && runner.os == 'Windows'",
            "Select runner-provisioned jb, verify roslynator (Windows)": "steps.verified.outputs.run_id == '' && runner.os == 'Windows'",
            "Verify runner-provisioned jb and roslynator (Linux)": "steps.verified.outputs.run_id == '' && runner.os != 'Windows'",
            "Build MFTLib (native Release + Debug, managed Release) (Windows)": "steps.verified.outputs.run_id == '' && runner.os == 'Windows'",
            "Build MFTLib (native and managed Release) (Linux)": "steps.verified.outputs.run_id == '' && runner.os != 'Windows'",
            "Restore (full solution)": "steps.verified.outputs.run_id == ''",
            "Build C#-capable aislop (pinned fork commit)": "steps.verified.outputs.run_id == ''",
            "aislop quality gate": "steps.verified.outputs.run_id == ''",
        }
        guarded = {
            block.splitlines()[0]: block
            for block in aislop_steps
            if block.splitlines()[0] in expected_aislop_guards
        }
        self.assertEqual(len(expected_aislop_guards), len(guarded))
        self.assertEqual(len(aislop_steps) - 1, len(guarded))
        for name, guard in expected_aislop_guards.items():
            self.assertIn(f"        if: {guard}\n", guarded[name], name)
        for step in ("ci/gates.sh test", "ci/gates.sh powershell-lint"):
            for block in ci.split("      - name: ")[1:]:
                if step in block:
                    self.assertIn("steps.verified.outputs.run_id == ''", block, step)
        # Main pushes measure no coverage, so every coverage step is off for them.
        coverage_steps = [
            block
            for block in ci.split("      - name: ")[1:]
            if "post-coverage-status.py" in block
            or "path: TestResults/**/coverage.cobertura.xml" in block
            or "ci/gates.sh ${{" in block
        ]
        self.assertEqual(6, len(coverage_steps))
        for block in coverage_steps:
            self.assertIn(
                "(github.event_name != 'push' || github.ref != 'refs/heads/main')",
                block,
            )
        self.assertEqual(
            2,
            ci.count(
                "CI_COLLECT_COVERAGE: ${{ (github.event_name == 'push' && github.ref == 'refs/heads/main') && 'false' || 'true' }}"
            ),
        )
        # Only the nightly run and manual dispatches run the Slow category.
        self.assertEqual(
            2,
            ci.count(
                "CI_TEST_SELECTION: ${{ (github.event_name == 'schedule' || github.event_name == 'workflow_dispatch') && 'full' || 'fast' }}"
            ),
        )
        self.assertNotIn("VERIFIED_RUN", ci)
        self.assertNotIn("VERIFIED_COMMIT", ci)
        self.assertNotIn("reused-from", ci)


if __name__ == "__main__":
    unittest.main()

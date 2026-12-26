"""The nightly coverage decrease comparison and its issue delivery."""

import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import coverage_decrease
from bash_resolution import resolve_bash
from test_ci_complete_job import workflow_jobs
from test_generate_test_report import GENERATOR, trx_text


def report(
    windows_line, windows_branch, linux_line, linux_branch, windows_covered=True
):
    windows = (
        f"| Managed coverage | Line | Branch |\n| --- | ---: | ---: |\n"
        f"| coverage.cobertura.xml | {windows_line}% | {windows_branch}% |\n"
        if windows_covered
        else "Windows CI did not run.\n"
    )
    return (
        "# Test report\n\n## Windows\n\n" + windows + "\n## Linux\n\n"
        "| Managed coverage | Line | Branch |\n| --- | ---: | ---: |\n"
        f"| coverage.cobertura.xml | {linux_line}% | {linux_branch}% |\n\nFull reports.\n"
    )


class Forge:
    def __init__(self, open_titles=(), fail=False):
        self.calls = []
        self.open_titles = list(open_titles)
        self.fail = fail

    def __call__(self, method, path, body=None):
        if self.fail:
            raise OSError("connection refused")
        self.calls.append((method, path, body))
        if method == "GET":
            return [
                {"title": title, "number": 7 + index}
                for index, title in enumerate(self.open_titles)
            ]
        return {"number": 9}


class CoverageDecreaseTests(unittest.TestCase):
    def test_measurements_read_each_platforms_managed_row(self):
        values = coverage_decrease.measurements(
            report("90.87", "80.00", "92.94", "88.52")
        )
        self.assertEqual(
            {"90.87", "80.00", "92.94", "88.52"}, {str(v) for v in values.values()}
        )
        self.assertEqual(4, len(values))

    def test_any_decrease_is_reported_with_no_tolerance(self):
        found = coverage_decrease.decreases(
            report("90.87", "80.00", "92.94", "88.52"),
            report("90.86", "80.00", "92.94", "88.52"),
        )
        self.assertEqual(["Windows managed line: 90.87% -> 90.86% (-0.01)"], found)

    def test_equal_or_higher_is_silent(self):
        base = report("90.87", "80.00", "92.94", "88.52")
        self.assertEqual([], coverage_decrease.decreases(base, base))
        self.assertEqual(
            [], coverage_decrease.decreases(base, report("91", "81", "93", "89"))
        )

    def test_a_platform_missing_from_either_report_is_not_compared(self):
        full = report("90.87", "80.00", "92.94", "88.52")
        skipped = report("0", "0", "92.94", "88.52", windows_covered=False)
        self.assertEqual([], coverage_decrease.decreases(full, skipped))
        self.assertEqual([], coverage_decrease.decreases(skipped, full))

    def test_a_first_decrease_creates_the_issue_with_the_run_link(self):
        forge = Forge()
        done = coverage_decrease.file_issue(
            ["Linux managed line: 93% -> 92% (-1)"], "https://run", forge
        )
        self.assertEqual("created 9", done)
        method, path, body = forge.calls[-1]
        self.assertEqual(("POST", "/issues"), (method, path))
        self.assertEqual(coverage_decrease.ISSUE_TITLE, body["title"])
        self.assertIn("- Linux managed line: 93% -> 92% (-1)", body["body"])
        self.assertIn("- Run: https://run", body["body"])

    def test_an_open_issue_gets_a_comment_instead(self):
        forge = Forge(open_titles=["Other", coverage_decrease.ISSUE_TITLE])
        done = coverage_decrease.file_issue(["x"], "https://run", forge)
        self.assertEqual("commented 8", done)
        self.assertEqual("/issues/8/comments", forge.calls[-1][1])

    def test_main_files_only_when_a_decrease_exists_and_fails_on_delivery_errors(self):
        with tempfile.TemporaryDirectory() as directory:
            previous = Path(directory) / "previous.md"
            current = Path(directory) / "current.md"
            previous.write_text(report("90", "80", "92", "88"), encoding="utf-8")
            current.write_text(report("90", "80", "91", "88"), encoding="utf-8")
            arguments = [
                "--previous",
                str(previous),
                "--current",
                str(current),
                "--file-issue",
            ]
            with (
                patch.dict("os.environ", {"RUN_URL": "https://run"}),
                patch.object(
                    coverage_decrease, "file_issue", return_value="created 1"
                ) as filed,
            ):
                coverage_decrease.main(arguments)
            self.assertEqual(1, filed.call_count)
            with (
                patch.dict("os.environ", {"RUN_URL": "https://run"}),
                patch.object(
                    coverage_decrease, "file_issue", side_effect=OSError("down")
                ),
                self.assertRaises(SystemExit) as raised,
            ):
                coverage_decrease.main(arguments)
            self.assertEqual(1, raised.exception.code)
            current.write_text(report("90", "80", "92", "88"), encoding="utf-8")
            with (
                patch.dict("os.environ", {"RUN_URL": "https://run"}),
                patch.object(coverage_decrease, "file_issue") as filed,
            ):
                coverage_decrease.main(arguments)
            filed.assert_not_called()

    def test_workflow_runs_decrease_notifier_on_threshold_failure_and_publishes_on_fetched_main(
        self,
    ):
        workflow = (
            Path(__file__).resolve().parent.parent / ".gitea/workflows/ci.yml"
        ).read_text(encoding="utf-8")
        self.assertIn(
            "coverage_gate_failed: ${{ steps.coverage_gate.outcome == 'failure' }}",
            workflow,
        )
        self.assertIn(
            "needs.test-windows.outputs.coverage_gate_failed == 'true'", workflow
        )
        self.assertIn(
            "needs.test-linux.outputs.coverage_gate_failed == 'true'", workflow
        )
        self.assertIn('--output-path "$RUNNER_TEMP/TEST-REPORT.md"', workflow)
        self.assertIn("git show FETCH_HEAD:TEST-REPORT.md", workflow)
        self.assertIn("git checkout --detach FETCH_HEAD", workflow)
        self.assertNotIn(
            "Main advanced; a newer run owns report publication.", workflow
        )

    def test_report_freshness_uses_fetched_baseline_not_tested_commit(self):
        steps = workflow_jobs(self)["publish-report"]["steps"]
        summary = next(step["run"] for step in steps if step.get("id") == "summary")
        publish = steps[-1]["run"]
        self.assertNotIn("globstar", summary)
        self.assertNotIn(",,}", summary)
        with tempfile.TemporaryDirectory() as directory:
            fixture = Path(directory)
            (fixture / "scripts").mkdir()
            shutil.copyfile(GENERATOR, fixture / "scripts" / GENERATOR.name)
            (fixture / "summary.sh").write_bytes(summary.encode())
            (fixture / "publish.sh").write_bytes(publish.encode())
            artifacts = fixture / "artifacts"
            (artifacts / "test-report-linux/run-1").mkdir(parents=True)
            (artifacts / "test-report-linux/run-1/result.trx").write_text(
                trx_text(1, 0, 0), encoding="utf-8"
            )
            (artifacts / "test-report-coverage/run-1/guid").mkdir(parents=True)
            (
                artifacts / "test-report-coverage/run-1/guid/coverage.cobertura.xml"
            ).write_text(
                '<coverage line-rate="0.94" branch-rate="0.90"/>', encoding="utf-8"
            )
            (artifacts / "test-report-coverage/run-1/In/HOST").mkdir(parents=True)
            (
                artifacts / "test-report-coverage/run-1/In/HOST/coverage.cobertura.xml"
            ).write_text(
                '<coverage line-rate="0.01" branch-rate="0.01"/>', encoding="utf-8"
            )
            result = subprocess.run(
                [resolve_bash(), "-c", REPORT_FRESHNESS_REPLAY],
                cwd=fixture,
                env={
                    **os.environ,
                    "BASH_COMPAT": "3.2",
                    "FIXTURE_PYTHON": Path(sys.executable).as_posix(),
                    "GIT_AUTHOR_NAME": "Fixture",
                    "GIT_AUTHOR_EMAIL": "fixture@example.invalid",
                    "GIT_COMMITTER_NAME": "Fixture",
                    "GIT_COMMITTER_EMAIL": "fixture@example.invalid",
                },
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


REPORT_FRESHNESS_REPLAY = r"""
set -euo pipefail
unset GIT_CONFIG_COUNT GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_COMMON_DIR
export GIT_CONFIG_GLOBAL="$PWD/empty.gitconfig" GIT_CONFIG_NOSYSTEM=1 GIT_ALLOW_PROTOCOL=file
git init -q -b main
git init -q --bare remote.git
git remote add origin ./remote.git
git add scripts
git commit -qm tested
SOURCE_COMMIT=$(git rev-parse HEAD)
export SOURCE_COMMIT
printf 'Generated at: 2026-12-09T00:00:00Z (workflow run creation time).\n' > TEST-REPORT.md
git add TEST-REPORT.md
git commit -qm baseline
printf 'advanced\n' > code.txt
git add code.txt
git commit -qm 'code advanced'
git push -q origin main
fetched=$(git rev-parse main)

export RUNNER_TEMP="$PWD/artifacts" GITHUB_OUTPUT="$PWD/output"
export SERVER_URL=https://forge.invalid REPOSITORY=fixture/repo GITEA_TOKEN=fixture
export WINDOWS_RESULT=skipped LINUX_VERIFIED_RUN=
curl() { printf '{"head_sha":"%s","created_at":"%s"}\n' "$SOURCE_COMMIT" "$created_at"; }
python3() { command "$FIXTURE_PYTHON" "$@"; }

for scenario in '10 2026-12-09T00:30:00+01:00 false' '30 2026-12-09T01:00:00Z true'; do
    read -r WORKFLOW_RUN created_at expected <<< "$scenario"
    export WORKFLOW_RUN
    git checkout -q --detach "$SOURCE_COMMIT"
    : > "$GITHUB_OUTPUT"
    (source summary.sh)
    publish=false
    if grep -qx 'publish=true' "$GITHUB_OUTPUT"; then
        publish=true
        (source publish.sh)
    fi
    if [[ "$publish" != "$expected" ]]; then
        echo "Run $WORKFLOW_RUN: expected notification and publication eligibility $expected, got $publish" >&2
        exit 1
    fi
    remote_tip=$(git --git-dir=remote.git rev-parse refs/heads/main)
    if [[ "$publish" == true ]]; then
        test "$(git rev-parse "$remote_tip^")" = "$fetched"
        git show "$remote_tip:TEST-REPORT.md" | grep -Fx "Source commit: $SOURCE_COMMIT"
    else
        test "$remote_tip" = "$fetched"
    fi
done
"""


if __name__ == "__main__":
    unittest.main()

"""The final pull request job must wait for every other job of the CI workflow."""

import json
import os
import shutil
import subprocess
import unittest
from pathlib import Path

from bash_resolution import resolve_bash

ROOT = Path(__file__).resolve().parents[1]
FINAL_JOB = "ci-complete"


def load_yaml_module(test_case):
    # Imported here: the Windows runner has no PyYAML; Linux CI enforces these checks.
    try:
        import yaml
    except ModuleNotFoundError:
        if os.name == "nt":
            test_case.skipTest("PyYAML workflow checks are enforced by Linux CI")
        raise
    return yaml


def workflow_jobs(test_case):
    yaml = load_yaml_module(test_case)
    document = yaml.safe_load((ROOT / ".gitea/workflows/ci.yml").read_text(encoding="utf-8"))
    return document["jobs"]


class CiCompleteJobTests(unittest.TestCase):
    def test_needs_every_other_job(self):
        jobs = workflow_jobs(self)
        others = set(jobs) - {FINAL_JOB}
        self.assertEqual(others, set(jobs[FINAL_JOB]["needs"]))

    def test_runs_only_for_pull_requests_after_every_needed_job(self):
        job = workflow_jobs(self)[FINAL_JOB]
        self.assertEqual("always() && github.event_name == 'pull_request'", job["if"])
        self.assertEqual("CI complete", job["name"])
        self.assertEqual("ubuntu-latest", job["runs-on"])

    def test_does_nothing_but_check_results(self):
        steps = workflow_jobs(self)[FINAL_JOB]["steps"]
        self.assertEqual(1, len(steps))
        step = steps[0]
        self.assertNotIn("uses", step)
        script = step["run"]

        try:
            bash = resolve_bash()
        except FileNotFoundError:
            bash = None
        jq = shutil.which("jq")
        if not bash or not jq:
            if os.name == "nt":
                self.skipTest("bash and jq step checks are enforced by Linux CI")
            self.fail("Linux contracts require bash and jq on PATH")

        cases = [
            (
                "all success or skipped",
                {
                    "test-linux": {"result": "success"},
                    "test-windows": {"result": "success"},
                    "init-verify": {"result": "skipped"},
                    "report-guard": {"result": "success"},
                    "publish-report": {"result": "skipped"},
                },
                0,
                None,
            ),
            (
                "upstream failure",
                {
                    "test-linux": {"result": "success"},
                    "test-windows": {"result": "failure"},
                    "init-verify": {"result": "skipped"},
                    "report-guard": {"result": "success"},
                    "publish-report": {"result": "skipped"},
                },
                1,
                "test-windows",
            ),
            (
                "upstream cancelled",
                {
                    "test-linux": {"result": "success"},
                    "test-windows": {"result": "cancelled"},
                    "init-verify": {"result": "skipped"},
                    "report-guard": {"result": "success"},
                    "publish-report": {"result": "skipped"},
                },
                1,
                "test-windows",
            ),
        ]

        for label, needs_payload, expected_code, expected_stderr in cases:
            with self.subTest(case=label):
                environment = {**os.environ, "NEEDS": json.dumps(needs_payload)}
                result = subprocess.run(
                    [bash, "-c", script],
                    env=environment,
                    capture_output=True,
                    text=True,
                    check=False,
                )
                self.assertEqual(
                    expected_code,
                    result.returncode,
                    f"stdout={result.stdout!r} stderr={result.stderr!r}",
                )
                if expected_stderr is not None:
                    self.assertIn(expected_stderr, result.stderr)


if __name__ == "__main__":
    unittest.main()

"""The final pull request job must wait for every other job of the CI workflow."""

import os
import subprocess
import tempfile
import unittest
from pathlib import Path

import fake_executables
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
        self.assertEqual("platform-agnostic-light", job["runs-on"])

    def test_pull_request_checks_run_the_shared_script_on_either_operating_system(self):
        jobs = workflow_jobs(self)
        self.assertEqual({"NEEDS": "${{ toJSON(needs) }}"}, jobs[FINAL_JOB]["steps"][-1]["env"])
        bash = resolve_bash()
        recorder = '#!/usr/bin/env bash\nprintf "%s %s\\n" "${0##*/}" "$*"\n'
        for job_id in (FINAL_JOB, "report-guard"):
            job = jobs[job_id]
            self.assertEqual("platform-agnostic-light", job["runs-on"])
            checkout, step = job["steps"]
            self.assertEqual("actions/checkout@v4", checkout["uses"])
            self.assertEqual("bash", step["shell"])
            for runner_os, python in (("Linux", "python3"), ("Windows", "python")):
                with self.subTest(job=job_id, runner_os=runner_os), tempfile.TemporaryDirectory() as directory:
                    environment = fake_executables.install(
                        Path(directory) / "executables",
                        {"python": recorder, "python3": recorder},
                        bash=bash,
                        ceiling=directory,
                    )
                    result = subprocess.run(
                        [bash, "-c", step["run"]],
                        env=environment | {"RUNNER_OS": runner_os},
                        capture_output=True,
                        text=True,
                        check=True,
                    )
                    self.assertEqual(f"{python} ci/pull_request_checks.py {job_id}\n", result.stdout)


if __name__ == "__main__":
    unittest.main()

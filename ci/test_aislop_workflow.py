"""Contracts for the aislop workflow: the gate carries the retired format and InspectCode checks and runs nightly."""

import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
NIGHTLY_GUARD = "github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off'"


def read_lines(relative):
    return (ROOT / relative).read_text(encoding="utf-8").splitlines()


def job_block(lines, name):
    start = lines.index(f"  {name}:")
    following = [
        index
        for index in range(start + 1, len(lines))
        if lines[index].startswith("  ") and not lines[index].startswith("   ") and lines[index].endswith(":")
    ]
    return lines[start : following[0] if following else len(lines)]


class AislopWorkflowTests(unittest.TestCase):
    def test_only_pull_requests_select_the_reduced_tier(self):
        lines = read_lines(".gitea/workflows/aislop.yml")
        triggers = lines[lines.index("on:") + 1 : lines.index("concurrency:")]
        self.assertEqual(
            ["  pull_request:", "  push:", "  schedule:", "  workflow_dispatch:"],
            [line for line in triggers if line.startswith("  ") and not line.startswith("   ")],
        )
        self.assertIn("    branches: [main, 'pr-crew/merge-train/**']", triggers)
        step = lines.index("      - name: aislop quality gate")
        self.assertIn(
            "          AISLOP_TIER: ${{ github.event_name == 'pull_request' && 'pull-request' || 'full' }}",
            lines[step:],
        )

    def test_the_single_job_runs_nightly_on_any_runner_and_honors_the_nightly_switch(self):
        lines = read_lines(".gitea/workflows/aislop.yml")
        self.assertIn("  schedule:", lines)
        self.assertEqual(1, sum(1 for line in lines if line.startswith("    - cron: ")))
        self.assertNotIn("  quality-gate-linux:", lines)
        gate = job_block(lines, "quality-gate")
        self.assertIn(f"    if: {NIGHTLY_GUARD}", gate)
        self.assertIn("    runs-on: platform-agnostic-light", gate)

    def test_config_opts_into_the_checks_ci_retired(self):
        config = read_lines(".aislop/config.yml")
        self.assertEqual(1, config.count("    jbExcludeTypes: []"))
        self.assertEqual(1, config.count("    subcommands: [whitespace, style, analyzers]"))

    def test_ci_workflow_no_longer_runs_the_retired_steps(self):
        text = chr(10).join(read_lines(".gitea/workflows/ci.yml"))
        for retired in (
            "ci/gates.sh format",
            "windows-gates.ps1 inspect",
            "JetBrains InspectCode",
            "Select runner-provisioned jb",
        ):
            self.assertNotIn(retired, text)


if __name__ == "__main__":
    unittest.main()

"""Contracts for ci/aislop-report-summary.js, which makes a red aislop gate explain itself."""

import json
import os
import subprocess
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SCRIPT = ROOT / "ci" / "aislop-report-summary.js"
MISSING_TOOLS_REPORT = ROOT / "ci" / "fixtures" / "aislop-report-missing-tools.json"


def run_summary(report, *arguments):
    return subprocess.run(
        ["node", str(SCRIPT), *arguments],
        capture_output=True,
        text=True,
        encoding="utf-8",
        env={**os.environ, "REPORT": str(report)},
        check=False,
    )


class AislopReportSummaryTests(unittest.TestCase):
    def test_tier_validation_checks_the_analyzers_and_requested_skip(self):
        cases = [
            ("full", [], ["ran"], ["ran"], None),
            ("pull-request", ["lint.csharp.jb"], ["skipped-by-request"], ["ran"], None),
            ("full", [], [], ["ran"], "jb inspectcode"),
            ("full", [], ["ran", "ran"], ["ran"], "jb inspectcode"),
            ("full", [], ["skipped-by-request"], ["ran"], "jb inspectcode"),
            ("full", [], ["ran"], [], "roslynator"),
            ("full", [], ["ran"], ["not-selected"], "roslynator"),
            ("full", ["lint.csharp.jb"], ["ran"], ["ran"], "skippedByRequest"),
            ("pull-request", [], ["skipped-by-request"], ["ran"], "skippedByRequest"),
            ("pull-request", ["lint.csharp.jb", "other"], ["skipped-by-request"], ["ran"], "skippedByRequest"),
            ("pull-request", ["lint.csharp.jb"], ["ran"], ["ran"], "jb inspectcode"),
            ("pull-request", ["lint.csharp.jb"], ["not-selected"], ["ran"], "jb inspectcode"),
            ("pull-request", ["lint.csharp.jb"], ["skipped-by-request"], ["not-selected"], "roslynator"),
        ]
        result = subprocess.run(
            ["node", "-e", """
const { tierMismatch } = require(process.argv[1]);
const cases = JSON.parse(require('node:fs').readFileSync(0, 'utf8'));
const results = cases.map(([tier, skippedByRequest, jb, roslynator]) => {
    const executions = [
        ...jb.map(status => ({ tool: 'jb inspectcode', status })),
        ...roslynator.map(status => ({ tool: 'roslynator', status })),
    ];
    return tierMismatch({ skippedByRequest, engines: { lint: { executions } } }, tier);
});
console.log(JSON.stringify(results));
""", str(SCRIPT)],
            input=json.dumps(cases), capture_output=True, text=True, check=False,
        )
        self.assertEqual(0, result.returncode, result.stderr)
        for case, mismatch in zip(cases, json.loads(result.stdout), strict=True):
            with self.subTest(case=case):
                if case[-1] is None:
                    self.assertIsNone(mismatch)
                else:
                    self.assertIn(case[-1], mismatch)

    def test_verify_tier_rejects_missing_tier_argument(self):
        result = run_summary(MISSING_TOOLS_REPORT, "--verify-tier")
        self.assertEqual(2, result.returncode, result.stdout + result.stderr)
        self.assertIn("tier", result.stderr)

    def test_lists_missing_tools_and_engine_failures(self):
        result = run_summary(MISSING_TOOLS_REPORT)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        lines = result.stdout.splitlines()
        self.assertIn("aislop missing tools: clang-format", lines)
        self.assertIn("aislop engine failure: ai-slop git ls-files .: exit 128", lines)
        self.assertIn("aislop findings by engine/severity: none", lines)

    def test_keeps_the_engine_line_format(self):
        result = run_summary(MISSING_TOOLS_REPORT)
        self.assertIn("aislop engine format: ran, 0 issues, 1.5s", result.stdout.splitlines())

    def test_exit_reason_names_missing_tools_at_a_perfect_score(self):
        result = run_summary(MISSING_TOOLS_REPORT, "--exit-reason", "100")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual(
            result.stdout.strip(),
            "aislop gate: exited nonzero at score 100 (failBelow 100); missing tools: clang-format; "
            "engine failures: ai-slop git ls-files .: exit 128; failed engines: ai-slop",
        )

    def test_exit_reason_is_silent_when_score_is_below_fail_below(self):
        result = run_summary(MISSING_TOOLS_REPORT, "--exit-reason", "101")
        self.assertEqual(result.stdout.strip(), "")


if __name__ == "__main__":
    unittest.main()

"""Contracts for ci/parse-jb-report.py, the manual tool that locates jb inspectcode findings."""

import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
TOOL = ROOT / "ci" / "parse-jb-report.py"
FIXTURE = ROOT / "ci" / "fixtures" / "jb-report-two-findings.sarif.json"


def run_tool(*arguments):
    return subprocess.run(
        [sys.executable, str(TOOL), *arguments],
        capture_output=True,
        text=True,
        encoding="utf-8",
        check=False,
    )


class ParseJbReportTests(unittest.TestCase):
    def test_prints_each_finding_as_uri_and_line(self):
        result = run_tool(str(FIXTURE))
        lines = [line.strip() for line in result.stdout.splitlines()]
        self.assertIn("GitWizard/Alpha.cs:12", lines)
        self.assertIn("GitWizardUI/Beta.cs:34", lines)
        self.assertIn("jb inspectcode: 2 finding(s)", lines)

    def test_any_finding_fails_the_gate(self):
        result = run_tool(str(FIXTURE))
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)

    def test_missing_report_exits_two(self):
        result = run_tool(str(FIXTURE.with_name("absent.json")))
        self.assertEqual(result.returncode, 2, result.stdout + result.stderr)

    def test_empty_results_passes_with_zero(self):
        with tempfile.TemporaryDirectory() as directory:
            report = Path(directory) / "empty.json"
            report.write_text('{"runs":[{"results":[]}]}', encoding="utf-8")
            result = run_tool(str(report))
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("jb inspectcode: 0 finding(s)", result.stdout)

    def test_results_without_physical_location_are_counted_and_fail(self):
        payload = {
            "runs": [
                {
                    "results": [
                        {"ruleId": "DefaultStringComparerUsage"},
                        {"ruleId": "DefaultStringComparerUsage", "locations": []},
                        {"ruleId": "MissingPhysicalLocation", "locations": [{}]},
                        {
                            "ruleId": "MissingArtifactUri",
                            "locations": [{"physicalLocation": {}}],
                        },
                    ]
                }
            ]
        }
        with tempfile.TemporaryDirectory() as directory:
            report = Path(directory) / "no-location.json"
            report.write_text(json.dumps(payload), encoding="utf-8")
            result = run_tool(str(report))
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
        self.assertNotIn("Traceback", result.stderr)
        lines = [line.strip() for line in result.stdout.splitlines()]
        self.assertIn("jb inspectcode: 4 finding(s)", lines)
        self.assertIn("2  DefaultStringComparerUsage", lines)
        self.assertIn("1  MissingPhysicalLocation", lines)
        self.assertIn("1  MissingArtifactUri", lines)

    def test_invalid_sarif_shape_exits_two(self):
        cases = (
            ("empty-object", "{}"),
            ("empty-runs", '{"runs":[]}'),
            ("missing-results", '{"runs":[{}]}'),
            ("null-results", '{"runs":[{"results":null}]}'),
            ("non-object-root", "[]"),
        )
        with tempfile.TemporaryDirectory() as directory:
            for name, content in cases:
                with self.subTest(case=name):
                    report = Path(directory) / f"{name}.json"
                    report.write_text(content, encoding="utf-8")
                    result = run_tool(str(report))
                    self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
                    self.assertIn("Invalid InspectCode SARIF report", result.stdout)
                    self.assertNotIn("Traceback", result.stderr)

    def test_usage_text_names_json_report(self):
        source = TOOL.read_text(encoding="utf-8")
        self.assertIn("python3 ci/parse-jb-report.py <report.json>", source)
        self.assertNotIn(".xml", source)


if __name__ == "__main__":
    unittest.main()

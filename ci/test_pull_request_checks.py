"""Behavior of the operating-system-neutral report-guard and ci-complete checks."""

import contextlib
import io
import json
import os
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import pull_request_checks


def run_check(name, **environment):
    """(exit code, stdout, stderr) of one check with the given environment."""
    output, errors = io.StringIO(), io.StringIO()
    with (
        patch.dict(os.environ, environment),
        contextlib.redirect_stdout(output),
        contextlib.redirect_stderr(errors),
    ):
        code = pull_request_checks.main([name])
    return code, output.getvalue(), errors.getvalue()


class CiCompleteCheckTests(unittest.TestCase):
    def test_only_success_and_skipped_pass(self):
        for result, expected in (
            ("success", 0),
            ("skipped", 0),
            ("failure", 1),
            ("cancelled", 1),
            ("", 1),
            (None, 1),
        ):
            with self.subTest(result=result):
                needs = {"test-core": {"result": "success"}, "test-windows": {"result": result}}
                code, output, errors = run_check("ci-complete", NEEDS=json.dumps(needs))
                self.assertEqual(expected, code)
                self.assertIn("test-core: success", output)
                self.assertEqual(expected == 1, "test-windows" in errors)
                self.assertNotIn("test-core", errors)

    def test_unusable_needs_fail(self):
        for needs in ("", "{}", "[]", "null", "not json", '{"test-core": "success"}', '{"test-core": {}}'):
            with self.subTest(needs=needs):
                self.assertEqual(1, run_check("ci-complete", NEEDS=needs)[0])


class ReportGuardCheckTests(unittest.TestCase):
    def setUp(self):
        self.directory = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.origin = self.directory / "origin.git"
        self.work = self.directory / "work"
        self.git(self.directory, "init", "--bare", "-b", "main", str(self.origin))
        self.git(self.directory, "clone", str(self.origin), str(self.work))
        self.commit("TEST-REPORT.md", "first\n")
        self.git(self.work, "push", "origin", "HEAD:main")
        self.git(self.work, "checkout", "-b", "change")
        self.commit("code.txt", "code\n")
        self.enterContext(contextlib.chdir(self.work))

    def git(self, directory, *arguments):
        return subprocess.run(
            ["git", "-c", "user.name=t", "-c", "user.email=t@example.test", *arguments],
            cwd=directory, check=True, capture_output=True, text=True,
        ).stdout.strip()

    def commit(self, path, content):
        (self.work / path).write_text(content)
        self.git(self.work, "add", "-A")
        self.git(self.work, "commit", "-m", path)

    def guard(self):
        return run_check("report-guard", PR_BASE=self.git(self.origin, "rev-parse", "main"))

    def test_other_changes_pass(self):
        self.assertEqual(0, self.guard()[0])

    def test_edits_and_deletions_of_the_report_fail(self):
        self.commit("TEST-REPORT.md", "edited\n")
        code, _, errors = self.guard()
        self.assertEqual(1, code)
        self.assertIn("TEST-REPORT.md is generated on main by CI", errors)
        self.git(self.work, "rm", "TEST-REPORT.md")
        self.git(self.work, "commit", "-m", "delete")
        self.assertEqual(1, self.guard()[0])

    def test_a_report_published_on_main_after_the_branch_was_cut_passes(self):
        self.git(self.work, "checkout", "main")
        self.commit("TEST-REPORT.md", "nightly\n")
        self.git(self.work, "push", "origin", "main")
        self.git(self.work, "checkout", "change")
        self.assertEqual(0, self.guard()[0])

    def test_an_unknown_base_fails_closed(self):
        for base in ("", "f" * 40):
            with self.subTest(base=base):
                self.assertEqual(1, run_check("report-guard", PR_BASE=base)[0])


if __name__ == "__main__":
    unittest.main()

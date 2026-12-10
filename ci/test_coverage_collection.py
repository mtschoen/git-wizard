"""Behavioral contract: every coverage-collecting test gate extends vstest's testhost shutdown wait.

vstest.console kills the testhost 100 ms after ending the session and only then lets the
Coverlet collector read the hits files, so a hits file written at process exit can be cut
short (docs/testing.md, Coverage collection). The fake dotnet below is the executable
boundary: it records the environment and arguments the real gate recipe hands it.
"""

import subprocess
import tempfile
import unittest
from pathlib import Path

import fake_executables
from bash_resolution import resolve_bash

ROOT = Path(__file__).resolve().parents[1]
REQUIRED_TIMEOUT = "120000"
try:
    BASH = resolve_bash()
except FileNotFoundError:
    BASH = None

RECORDING_DOTNET = """#!/usr/bin/env bash
printf '%s\\n' "${VSTEST_TESTHOST_SHUTDOWN_TIMEOUT-unset}" > "$RECORD_DIRECTORY/timeout"
printf '%s\\n' "$@" > "$RECORD_DIRECTORY/arguments"
"""


@unittest.skipUnless(BASH, "bash is required")
class CoverageCollectionTests(unittest.TestCase):
    def test_test_gate_extends_shutdown_wait_over_caller_value(self):
        scratch = ROOT / "artifacts"
        scratch.mkdir(exist_ok=True)
        directory = Path(self.enterContext(tempfile.TemporaryDirectory(dir=scratch)))
        fakes = fake_executables.install(
            directory / "executables",
            {"dotnet": RECORDING_DOTNET},
            bash=BASH,
            ceiling=directory,
        )
        for caller_value in (None, "100"):
            with self.subTest(caller_value=caller_value):
                environment = dict(
                    fakes,
                    RECORD_DIRECTORY=str(directory),
                    CI_RESULTS_DIRECTORY=str(directory / "results"),
                )
                environment.pop("VSTEST_TESTHOST_SHUTDOWN_TIMEOUT", None)
                if caller_value is not None:
                    environment["VSTEST_TESTHOST_SHUTDOWN_TIMEOUT"] = caller_value
                result = subprocess.run(
                    [BASH, "ci/gates.sh", "test"],
                    cwd=ROOT,
                    env=environment,
                    capture_output=True,
                    text=True,
                    check=False,
                )
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
                arguments = (directory / "arguments").read_text().splitlines()
                self.assertIn("--collect:XPlat Code Coverage", arguments)
                self.assertEqual(
                    REQUIRED_TIMEOUT, (directory / "timeout").read_text().strip()
                )

    def test_test_gate_selects_the_fast_tests_unless_the_run_is_full(self):
        scratch = ROOT / "artifacts"
        scratch.mkdir(exist_ok=True)
        directory = Path(self.enterContext(tempfile.TemporaryDirectory(dir=scratch)))
        fakes = fake_executables.install(
            directory / "executables",
            {"dotnet": RECORDING_DOTNET},
            bash=BASH,
            ceiling=directory,
        )
        cases = (
            (None, 0, True),
            ("fast", 0, True),
            ("full", 0, False),
            ("everything", 2, False),
        )
        for selection, expected_exit, filtered in cases:
            with self.subTest(selection=selection):
                environment = dict(
                    fakes,
                    RECORD_DIRECTORY=str(directory),
                    CI_RESULTS_DIRECTORY=str(directory / "results"),
                )
                environment.pop("CI_TEST_SELECTION", None)
                if selection is not None:
                    environment["CI_TEST_SELECTION"] = selection
                (directory / "arguments").unlink(missing_ok=True)
                result = subprocess.run(
                    [BASH, "ci/gates.sh", "test"],
                    cwd=ROOT,
                    env=environment,
                    capture_output=True,
                    text=True,
                    check=False,
                )
                self.assertEqual(expected_exit, result.returncode, result.stdout + result.stderr)
                if expected_exit != 0:
                    self.assertFalse((directory / "arguments").exists())
                    continue
                arguments = (directory / "arguments").read_text().splitlines()
                self.assertEqual(filtered, "--filter" in arguments)
                if filtered:
                    self.assertEqual(
                        "Category!=Slow", arguments[arguments.index("--filter") + 1]
                    )


if __name__ == "__main__":
    unittest.main()

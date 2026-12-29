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

    def test_test_gate_composes_the_scope_and_selection_filters(self):
        scratch = ROOT / "artifacts"
        scratch.mkdir(exist_ok=True)
        directory = Path(self.enterContext(tempfile.TemporaryDirectory(dir=scratch)))
        fakes = fake_executables.install(
            directory / "executables",
            {"dotnet": RECORDING_DOTNET},
            bash=BASH,
            ceiling=directory,
        )
        non_admin = "Category!=RequiresAdmin"
        fast = f"Category!=Slow&{non_admin}"
        core, os_specific = "Category!=OsSpecific", "Category=OsSpecific"
        cases = (
            (None, None, 0, fast),
            ("", "", 0, fast),
            (None, "fast", 0, fast),
            (None, "full", 0, non_admin),
            (None, "everything", 2, None),
            ("all", None, 0, fast),
            ("all", "full", 0, non_admin),
            ("core", None, 0, f"{core}&{fast}"),
            ("core", "fast", 0, f"{core}&{fast}"),
            ("core", "full", 0, f"{core}&{non_admin}"),
            ("os-specific", None, 0, f"{os_specific}&{fast}"),
            ("os-specific", "fast", 0, f"{os_specific}&{fast}"),
            ("os-specific", "full", 0, f"{os_specific}&{non_admin}"),
            ("windows", "fast", 2, None),
            ("core", "everything", 2, None),
        )
        for scope, selection, expected_exit, expected_filter in cases:
            with self.subTest(scope=scope, selection=selection):
                environment = dict(
                    fakes,
                    RECORD_DIRECTORY=str(directory),
                    CI_RESULTS_DIRECTORY=str(directory / "results"),
                )
                for name, value in (("CI_TEST_SCOPE", scope), ("CI_TEST_SELECTION", selection)):
                    environment.pop(name, None)
                    if value is not None:
                        environment[name] = value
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
                filters = [
                    arguments[index + 1]
                    for index, argument in enumerate(arguments)
                    if argument == "--filter"
                ]
                self.assertEqual([expected_filter], filters)


if __name__ == "__main__":
    unittest.main()

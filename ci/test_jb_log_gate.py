"""Contracts for ci/windows-gates.ps1 inspect: a zero jb exit must not pass when jb logged an analyzer load failure."""

import os
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
GATE = ROOT / "ci" / "jb-log-gate.ps1"
INSPECT_GATE = ROOT / "ci" / "windows-gates.ps1"
FIXTURES = ROOT / "ci" / "fixtures"
HIDDEN_WINDOW = getattr(subprocess, "CREATE_NO_WINDOW", 0) if sys.platform == "win32" else 0
EMPTY_SARIF = '{"runs":[{"results":[]}]}'


def run_log_gate(*logs):
    return subprocess.run(
        [shutil.which("pwsh"), "-NoProfile", "-File", str(GATE), *map(str, logs)],
        capture_output=True,
        text=True,
        encoding="utf-8",
        check=False,
        creationflags=HIDDEN_WINDOW,
    )


def write_jb_double(directory, stdout_fixture=None, stderr_fixture=None):
    script = directory / "jb-double.py"
    lines = [
        "import sys",
        "from pathlib import Path",
        "report = next(a[3:] for a in sys.argv[1:] if a.startswith('-o='))",
        f"Path(report).write_text({EMPTY_SARIF!r}, encoding='utf-8')",
    ]
    if stdout_fixture is not None:
        lines.append(f"sys.stdout.write(Path({str(stdout_fixture)!r}).read_text(encoding='utf-8'))")
    if stderr_fixture is not None:
        lines.append(f"sys.stderr.write(Path({str(stderr_fixture)!r}).read_text(encoding='utf-8'))")
    script.write_text("\n".join(lines) + "\n", encoding="utf-8")
    if os.name == "nt":
        launcher = directory / "jb.cmd"
        launcher.write_text(f'@"{sys.executable}" "{script}" %*\r\n', encoding="utf-8")
    else:
        launcher = directory / "jb"
        launcher.write_text(f'#!/usr/bin/env sh\nexec "{sys.executable}" "{script}" "$@"\n', encoding="utf-8")
        launcher.chmod(launcher.stat().st_mode | stat.S_IEXEC)


def run_inspect_gate(stdout_fixture=None, stderr_fixture=None):
    with tempfile.TemporaryDirectory() as scratch:
        directory = Path(scratch)
        stubs = directory / "bin"
        stubs.mkdir()
        write_jb_double(stubs, stdout_fixture=stdout_fixture, stderr_fixture=stderr_fixture)
        environment = {
            **os.environ,
            "JB_STUB_BIN": str(stubs),
            "JB_INSPECT_GATE": str(INSPECT_GATE),
            "CI_RESULTS_DIRECTORY": str(directory / "results"),
        }
        # PowerShell installed as a dotnet global tool prepends ~/.dotnet/tools to
        # PATH on startup; re-prepending JB_STUB_BIN inside the session ensures the
        # PATH-local jb double wins even when jb is also installed globally.
        command = (
            "$env:PATH = $env:JB_STUB_BIN + [IO.Path]::PathSeparator + $env:PATH; "
            "& $env:JB_INSPECT_GATE inspect; exit $LASTEXITCODE"
        )
        return subprocess.run(
            [shutil.which("pwsh"), "-NoProfile", "-Command", command],
            cwd=ROOT,
            env=environment,
            capture_output=True,
            text=True,
            encoding="utf-8",
            check=False,
            creationflags=HIDDEN_WINDOW,
        )


@unittest.skipUnless(shutil.which("pwsh"), "pwsh is required for the InspectCode gate")
class JbLogGateTests(unittest.TestCase):
    def test_clean_log_passes(self):
        result = run_log_gate(FIXTURES / "jb-log-clean.txt")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_stderr_analyzer_load_error_fails_and_names_the_assembly_issue_709(self):
        result = run_inspect_gate(
            stdout_fixture=FIXTURES / "jb-log-clean.txt",
            stderr_fixture=FIXTURES / "jb-log-analyzer-load-error.txt",
        )
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        output = result.stdout + result.stderr
        self.assertIn("Microsoft.Bcl.AsyncInterfaces, Version=10.0.0.10", output)
        self.assertIn("::error::jb inspectcode could not load an analyzer:", output)


if __name__ == "__main__":
    unittest.main()

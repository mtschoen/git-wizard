"""Contracts for scripts/verify-windows.sh without reaching a remote host."""

import os
import re
import shlex
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import fake_executables
from bash_resolution import resolve_bash

ROOT = Path(__file__).resolve().parents[1]
SCRIPT = ROOT / "scripts" / "verify-windows.sh"
try:
    BASH = resolve_bash()
except FileNotFoundError:
    BASH = None
PWSH = shutil.which("pwsh")


@unittest.skipUnless(BASH, "bash is required")
class VerifyWindowsTests(unittest.TestCase):
    def test_script_parses(self):
        result = subprocess.run([BASH, "-n", str(SCRIPT)], capture_output=True, text=True, check=False)
        self.assertEqual(result.returncode, 0, result.stderr)

    def _run_verify_windows(self, stub_path, scripts, *, extra_env=None, strip_env=(), ref="abcdef1"):
        base = dict(os.environ)
        if extra_env:
            base.update(extra_env)
        for key in strip_env:
            base.pop(key, None)
        environment = fake_executables.install(
            stub_path,
            scripts,
            bash=BASH,
            ceiling=stub_path,
            base=base,
        )
        return subprocess.run(
            [BASH, str(SCRIPT), ref],
            capture_output=True,
            text=True,
            check=False,
            env=environment,
        )

    def test_shadowed_ssh_fails_closed_before_script_runs_issue_1063(self):
        with tempfile.TemporaryDirectory() as directory:
            scratch = Path(directory)
            shadow_path = scratch / "shadow"
            shadow_path.mkdir()
            marker = scratch / "shadow-ran"
            shadow_ssh = shadow_path / "ssh"
            shadow_ssh.write_text(
                "#!/usr/bin/env bash\n"
                f"touch {shlex.quote(str(marker))}\nexit 97\n",
                encoding="utf-8",
                newline="\n",
            )
            shadow_ssh.chmod(0o755)
            launcher = scratch / ("bash-launcher.cmd" if os.name == "nt" else "bash-launcher")
            if os.name == "nt":
                launcher_source = f'@echo off\nset "PATH={shadow_path};%PATH%"\n"{BASH}" %*\n'
            else:
                launcher_source = (
                    "#!/usr/bin/env bash\n"
                    f"export PATH={shlex.quote(str(shadow_path))}:\"$PATH\"\n"
                    f"exec {shlex.quote(BASH)} \"$@\"\n"
                )
            launcher.write_text(launcher_source, encoding="utf-8", newline="\n")
            launcher.chmod(0o755)

            with (
                mock.patch(f"{__name__}.BASH", str(launcher)),
                self.assertRaisesRegex(AssertionError, r"shadow/ssh.*not the fake"),
            ):
                self.capture_bootstrap_command()

            self.assertFalse(marker.exists(), "the shadow ssh must never run")

    def test_missing_reference_prints_usage_and_fails(self):
        result = subprocess.run([BASH, str(SCRIPT)], capture_output=True, text=True, check=False)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("verify-windows.sh <ref>", result.stderr)

    def test_missing_host_or_remote_prints_usage_and_exits_two_before_any_remote_call(self):
        for environment in ({}, {"HOST": "operator@example"}, {"REMOTE": "C:/checkout"}):
            with self.subTest(environment=environment):
                base = {key: value for key, value in os.environ.items() if key not in ("HOST", "REMOTE")}
                base.update(environment)
                result = subprocess.run(
                    [BASH, str(SCRIPT), "abcdef1"],
                    capture_output=True,
                    text=True,
                    check=False,
                    env=base,
                )
                self.assertEqual(result.returncode, 2, result.stdout + result.stderr)
                self.assertIn("usage: HOST=<user@host> REMOTE=<checkout path> verify-windows.sh <ref>", result.stderr)
                self.assertEqual(result.stdout, "")

    def test_unresolvable_reference_fails_before_any_remote_call(self):
        result = subprocess.run(
            [BASH, str(SCRIPT), "not-a-real-ref!"],
            capture_output=True,
            text=True,
            check=False,
            env={"PATH": "/usr/bin:/bin", "HOST": "invalid-host.invalid"},
        )
        self.assertEqual(result.returncode, 1, result.stdout + result.stderr)

    def test_script_has_no_encoded_or_base64_powershell(self):
        text = SCRIPT.read_text(encoding="utf-8")
        for forbidden in ("EncodedCommand", "FromBase64String", "base64"):
            self.assertNotIn(forbidden, text)

    def test_remote_step_is_one_ssh_call_with_script_on_stdin(self):
        with tempfile.TemporaryDirectory() as stub_directory:
            stub_path = Path(stub_directory)
            capture_path = stub_path / "captured.ps1"
            log_path = stub_path / "ssh.log"
            scp_log_path = stub_path / "scp.log"
            result = self._run_verify_windows(
                stub_path,
                {
                    "scp": "#!/usr/bin/env bash\n"
                    f'echo scp "$@" >> "{scp_log_path.as_posix()}"\n',
                    "ssh": "#!/usr/bin/env bash\n"
                    f'printf "%s\\n" "${{@: -1}}" >> "{log_path.as_posix()}"\n'
                    f'cat > "{capture_path.as_posix()}"\necho remote-failed >&2\nexit 1\n',
                },
                extra_env={
                    "HOST": "operator@example",
                    "REMOTE": "C:/it's/checkout",
                    "MFTLIB_URL": "git@example:o'brien/MFTLib.git",
                },
            )

            self.assertEqual(result.returncode, 1, result.stdout + result.stderr)
            self.assertIn("RESULT: FAIL (checkout)", result.stdout)
            self.assertFalse(scp_log_path.exists(), "scp must not be used")
            commands = log_path.read_text(encoding="utf-8").splitlines()
            self.assertEqual(len(commands), 1, commands)
            command = commands[0]
            prefix = 'powershell -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "'
            self.assertTrue(command.startswith(prefix) and command.endswith('"'), command)
            bootstrap = command[len(prefix) : -1]
            self.assertNotIn("$", bootstrap)
            self.assertNotIn('"', bootstrap)
            self.assertLess(len(bootstrap), 1000)
            for forbidden in ("EncodedCommand", "FromBase64String", "Invoke-Expression", "iex", "scriptblock"):
                self.assertNotIn(forbidden, command)
            token = re.search(r"'verify-windows-([^']*)\.ps1'", bootstrap).group(1)
            self.assertRegex(token, r"^[0-9a-f]{16}$")
            self.assertEqual(bootstrap.count(f"verify-windows-{token}.ps1"), 3, bootstrap)
            self.assertIn("[Console]::InputEncoding=[Text.UTF8Encoding]::new(0)", bootstrap)
            self.assertIn("[Console]::In.ReadToEnd()", bootstrap)
            self.assertIn("[Text.UTF8Encoding]::new(1)", bootstrap)
            self.assertIn("try { [IO.File]::WriteAllText((Join-Path", bootstrap)
            self.assertIn("catch { [Console]::Error.WriteLine((Get-Variable -Name _ -ValueOnly)); exit 1 }", bootstrap)
            self.assertIn("finally { Remove-Item -LiteralPath (Join-Path", bootstrap)
            self.assertIn("exit (Get-Variable LASTEXITCODE -ValueOnly -ErrorAction Ignore)", bootstrap)
            script = capture_path.read_bytes().decode("utf-8")
            self.assertIn("$remote = 'C:/it''s/checkout'", script)
            self.assertIn("$mftlibUrl = 'git@example:o''brien/MFTLib.git'", script)
            self.assertIn("$targetRef = 'abcdef1'", script)

    def test_every_sdk_step_opts_out_of_certificate_provisioning_before_first_dotnet(self):
        optout = "$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'"
        with tempfile.TemporaryDirectory() as stub_directory:
            stub_path = Path(stub_directory)
            counter_path = stub_path / "counter"
            self._run_verify_windows(
                stub_path,
                {
                    "ssh": "#!/usr/bin/env bash\n"
                    f'count=$(( $(cat "{counter_path.as_posix()}" 2>/dev/null || echo 0) + 1 ))\n'
                    f'echo $count > "{counter_path.as_posix()}"\n'
                    f'cat > "{stub_path.as_posix()}/step-$count.ps1"\necho Passed!\nexit 0\n'
                },
                extra_env={"HOST": "operator@example", "REMOTE": "C:/checkout"},
                strip_env=("DOTNET_GENERATE_ASPNET_CERTIFICATE",),
            )
            steps = [path.read_text(encoding="utf-8") for path in sorted(stub_path.glob("step-*.ps1"))]
        first_sdk_call = re.compile(r"^dotnet ", re.MULTILINE)
        sdk_steps = [step for step in steps if first_sdk_call.search(step)]
        self.assertEqual(len(sdk_steps), 2, "expected the managed build and the test step")
        for step in sdk_steps:
            self.assertIn(optout, step)
            self.assertLess(step.index(optout), first_sdk_call.search(step).start())

    def capture_bootstrap_command(self):
        with tempfile.TemporaryDirectory() as stub_directory:
            stub_path = Path(stub_directory)
            log_path = stub_path / "ssh.log"
            self._run_verify_windows(
                stub_path,
                {
                    "ssh": "#!/usr/bin/env bash\n"
                    f'printf "%s\\n" "${{@: -1}}" >> "{log_path.as_posix()}"\ncat >/dev/null\nexit 1\n'
                },
                extra_env={"HOST": "o@e", "REMOTE": "C:/checkout"},
            )
            command = log_path.read_text(encoding="utf-8").splitlines()[0]
        prefix = 'powershell -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "'
        return command[len(prefix) : -1]

    @unittest.skipUnless(shutil.which("powershell") or PWSH, "PowerShell is required")
    def test_bootstrap_reports_script_failures_as_nonzero(self):
        shell = shutil.which("powershell") or PWSH
        bootstrap = self.capture_bootstrap_command()
        cases = {"exit 7": 7, "Write-Output ok": 0, "this is invalid (": "nonzero", "throw 'boom'": "nonzero"}
        for script, expected in cases.items():
            with self.subTest(script=script):
                result = subprocess.run(
                    [
                        shell,
                        "-NoLogo",
                        "-NoProfile",
                        "-NonInteractive",
                        "-ExecutionPolicy",
                        "Bypass",
                        "-Command",
                        bootstrap,
                    ],
                    input=script.encode("utf-8"),
                    capture_output=True,
                    check=False,
                )
                if expected == "nonzero":
                    self.assertNotEqual(result.returncode, 0, result.stderr)
                else:
                    self.assertEqual(result.returncode, expected, result.stderr)

    def test_remote_value_single_quote_delimiters_are_doubled(self):
        quotes = ("'", "\u2018", "\u2019", "\u201a", "\u201b")
        for quote in quotes:
            with self.subTest(quote=quote):
                remote_value = f"safe{quote}; Write-Output INJECTED; #"
                doubled_quote = quote * 2
                expected_assignment = f"$remote = 'safe{doubled_quote}; Write-Output INJECTED; #'"
                with tempfile.TemporaryDirectory() as stub_directory:
                    stub_path = Path(stub_directory)
                    capture_path = stub_path / "captured.ps1"
                    self._run_verify_windows(
                        stub_path,
                        {
                            "ssh": "#!/usr/bin/env bash\n"
                            f'cat > "{capture_path.as_posix()}"\nexit 1\n'
                        },
                        extra_env={
                            "HOST": "operator@example",
                            "REMOTE": remote_value,
                        },
                    )
                    script = capture_path.read_bytes().decode("utf-8")
                    self.assertIn(expected_assignment, script)

                    if PWSH:
                        eval_script = stub_path / "eval.ps1"
                        output_path = stub_path / "output.txt"
                        eval_script.write_text(
                            f"{expected_assignment}\n"
                            f"[System.IO.File]::WriteAllText($args[0], $remote, [System.Text.Encoding]::UTF8)\n",
                            encoding="utf-8-sig",
                        )
                        eval_result = subprocess.run(
                            [
                                PWSH,
                                "-NoProfile",
                                "-File",
                                str(eval_script),
                                str(output_path),
                            ],
                            capture_output=True,
                            text=True,
                            check=False,
                        )
                        self.assertEqual(eval_result.returncode, 0, eval_result.stderr)
                        self.assertNotIn("INJECTED", eval_result.stdout)
                        self.assertEqual(output_path.read_text(encoding="utf-8-sig"), remote_value)

    def test_bash_3_2_compat_doubles_single_quote_delimiters_without_literal_double_quotes(self):
        remote_value = "a'b\u2018c\u2019d\u201ae\u201bf"
        expected_assignment = "$remote = 'a''b\u2018\u2018c\u2019\u2019d\u201a\u201ae\u201b\u201bf'"
        with tempfile.TemporaryDirectory() as stub_directory:
            stub_path = Path(stub_directory)
            capture_path = stub_path / "captured.ps1"
            self._run_verify_windows(
                stub_path,
                {
                    "ssh": "#!/usr/bin/env bash\n"
                    f'cat > "{capture_path.as_posix()}"\nexit 1\n'
                },
                extra_env={
                    "BASH_COMPAT": "3.2",
                    "HOST": "operator@example",
                    "REMOTE": remote_value,
                },
            )
            script = capture_path.read_bytes().decode("utf-8")
            self.assertIn(expected_assignment, script)


if __name__ == "__main__":
    unittest.main()

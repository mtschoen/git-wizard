"""ci/init.py restores a checkout and builds through ci/gates.sh; every command is a patched seam."""

import contextlib
import io
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import init
from bash_resolution import resolve_bash

ROOT = Path(__file__).resolve().parent.parent
BASH = "/usr/bin/bash"


def completed(status=0, output=""):
    return subprocess.CompletedProcess([], status, output, "")


class FakeCommands:
    """Records every command and answers by its leading words; unlisted commands succeed."""

    def __init__(self, answers=None):
        self.answers = answers or {}
        self.commands = []

    def __call__(self, command, root, capture=False):
        if command[1:] != ["--version"]:
            self.commands.append(list(command))
        for prefix, result in self.answers.items():
            if " ".join(command[: len(prefix.split())]) == prefix:
                return result
        return completed()


def tools(*present):
    return lambda name: f"/tools/{name}" if name in present else None


def run_main(arguments, fake, present=("dotnet", "aislop"), windows=False, macos=False):
    output = io.StringIO()
    errors = io.StringIO()
    with (
        patch.object(init, "run_command", fake),
        patch.object(init, "is_windows", return_value=windows),
        patch.object(init, "is_macos", return_value=macos),
        patch.object(init.shutil, "which", tools(*present)),
        patch.object(init, "resolve_bash", return_value=BASH),
        contextlib.redirect_stdout(output),
        contextlib.redirect_stderr(errors),
    ):
        code = init.main(arguments, root=ROOT)
    return code, output.getvalue(), errors.getvalue()


class ArgumentTests(unittest.TestCase):
    def test_build_flag_is_the_only_option(self):
        self.assertFalse(init.parse_arguments([]).build)
        self.assertTrue(init.parse_arguments(["--build"]).build)
        for flag in ("--bogus", "--b"):
            with (
                self.subTest(flag=flag),
                contextlib.redirect_stderr(io.StringIO()),
                self.assertRaises(SystemExit) as raised,
            ):
                init.parse_arguments([flag])
            self.assertEqual(2, raised.exception.code)

    def test_children_never_install_the_development_certificate(self):
        with patch.dict(os.environ, {"DOTNET_GENERATE_ASPNET_CERTIFICATE": "true"}):
            self.assertEqual(
                "false", init.child_environment()["DOTNET_GENERATE_ASPNET_CERTIFICATE"]
            )


class PrerequisiteTests(unittest.TestCase):
    def check(self, present, windows, macos=False):
        with (
            patch.object(
                init, "run_command", FakeCommands({"": completed(0, "1.2.3\n")})
            ),
            contextlib.redirect_stdout(io.StringIO()) as output,
        ):
            return *init.check_prerequisites(
                ROOT, tools(*present), windows, macos
            ), output.getvalue()

    def test_linux_requires_the_native_toolchain(self):
        dotnet, aislop, missing, report = self.check(
            ("dotnet", "aislop", "cmake"), windows=False
        )
        self.assertEqual("/tools/dotnet", dotnet)
        self.assertEqual("/tools/aislop", aislop)
        self.assertEqual(2, len(missing))
        self.assertTrue(missing[0].startswith("ninja - "))
        self.assertTrue(missing[1].startswith("g++ - "))
        self.assertIn("cmake", report)

    def test_macos_requires_no_native_toolchain(self):
        _, _, missing, report = self.check(("dotnet", "aislop"), windows=False, macos=True)
        self.assertEqual([], missing)
        for tool in (*init.LINUX_NATIVE_TOOLS, "MSBuild"):
            self.assertNotIn(tool, report)

    def test_windows_reports_msbuild_through_the_gate_discovery(self):
        fake = FakeCommands({"": completed(0, "C:/VS/MSBuild.exe\n")})
        with (
            patch.object(init, "run_command", fake),
            contextlib.redirect_stdout(io.StringIO()) as output,
        ):
            _, _, missing = init.check_prerequisites(
                ROOT, tools("dotnet", "aislop", "pwsh"), True
            )
        self.assertEqual([], missing)
        self.assertIn("C:/VS/MSBuild.exe", output.getvalue())
        self.assertIn(
            [
                "/tools/pwsh",
                "-NoProfile",
                "-ExecutionPolicy",
                "Bypass",
                "-File",
                "ci/windows-gates.ps1",
                "msbuild",
            ],
            fake.commands,
        )

    def test_windows_without_msbuild_lists_the_visual_studio_prerequisite(self):
        for present, status in (
            (("dotnet", "aislop", "powershell"), 1),
            (("dotnet", "aislop"), 0),
        ):
            with self.subTest(present=present):
                fake = FakeCommands({"": completed(status, "")})
                with (
                    patch.object(init, "run_command", fake),
                    contextlib.redirect_stdout(io.StringIO()),
                ):
                    _, _, missing = init.check_prerequisites(
                        ROOT, tools(*present), True
                    )
                self.assertEqual([init.MSBUILD_MISSING], missing)

    def test_linux_does_not_look_for_msbuild(self):
        fake = FakeCommands()
        with (
            patch.object(init, "run_command", fake),
            contextlib.redirect_stdout(io.StringIO()),
        ):
            init.check_prerequisites(
                ROOT, tools("dotnet", "aislop", "cmake", "ninja", "g++"), False, False
            )
        self.assertFalse(
            any("windows-gates.ps1" in " ".join(command) for command in fake.commands)
        )

    def test_missing_dotnet_and_aislop_are_reported(self):
        dotnet, aislop, missing, report = self.check((), windows=True)
        self.assertIsNone(dotnet)
        self.assertIsNone(aislop)
        self.assertEqual(
            [init.DOTNET_MISSING, init.MSBUILD_MISSING, init.AISLOP_MISSING], missing
        )
        self.assertIn("MISSING", report)


class RestoreTests(unittest.TestCase):
    def test_restore_runs_in_order_and_exits_zero(self):
        fake = FakeCommands()
        code, output, _ = run_main([], fake)
        self.assertEqual(0, code)
        self.assertEqual(
            [
                ["git", "submodule", "update", "--init", "--recursive"],
                ["git", "submodule", "status", "--", "external/MFTLib"],
                ["dotnet", "restore", "git-wizard.slnx"],
                ["/tools/aislop", "hook", "install", "claude", "--project"],
            ],
            fake.commands[:4],
        )
        self.assertNotIn(["bash"], [command[:1] for command in fake.commands])
        self.assertIn("NuGet packages restored", output)
        self.assertIn("Next: ", output)

    def test_missing_dotnet_stops_before_any_step(self):
        fake = FakeCommands()
        code, output, errors = run_main([], fake, present=("aislop",))
        self.assertEqual(1, code)
        self.assertEqual([], [c for c in fake.commands if c[0] in ("git", "dotnet")])
        self.assertIn("Cannot continue without the dotnet SDK.", errors)
        self.assertIn(init.DOTNET_MISSING, output)

    def test_submodule_checkout_failure_exits_one(self):
        fake = FakeCommands({"git submodule update": completed(1)})
        code, _, errors = run_main([], fake)
        self.assertEqual(1, code)
        self.assertIn("Submodule checkout failed.", errors)
        self.assertNotIn("dotnet", [command[0] for command in fake.commands])

    def test_out_of_sync_submodule_exits_one(self):
        for marker in "-+U":
            with self.subTest(marker=marker):
                fake = FakeCommands(
                    {
                        "git submodule status": completed(
                            0, f"{marker}abc external/MFTLib\n"
                        )
                    }
                )
                code, _, errors = run_main([], fake)
                self.assertEqual(1, code)
                self.assertIn("did not sync to the pinned commit", errors)

    def test_synced_submodule_passes(self):
        fake = FakeCommands(
            {
                "git submodule status": completed(
                    0, " abc external/MFTLib (heads/main)\n"
                )
            }
        )
        self.assertEqual(0, run_main([], fake)[0])

    def test_restore_failure_exits_one(self):
        fake = FakeCommands({"dotnet restore": completed(1)})
        code, _, errors = run_main([], fake)
        self.assertEqual(1, code)
        self.assertIn("Restore failed.", errors)

    def test_missing_aislop_skips_agent_files_and_lists_the_prerequisite(self):
        fake = FakeCommands()
        code, output, _ = run_main([], fake, present=("dotnet",))
        self.assertEqual(0, code)
        self.assertIn("Skipping agent instruction files", output)
        self.assertIn(init.AISLOP_MISSING, output)
        self.assertNotIn(
            "hook", [command[1] for command in fake.commands if len(command) > 1]
        )

    def test_aislop_failure_exits_one(self):
        fake = FakeCommands({"/tools/aislop hook": completed(1)})
        code, _, errors = run_main([], fake)
        self.assertEqual(1, code)
        self.assertIn("aislop hook install failed.", errors)


class SettingsNormalizationTests(unittest.TestCase):
    def run_case(self, diff_status, porcelain):
        fake = FakeCommands(
            {"git diff": completed(diff_status), "git status": completed(0, porcelain)}
        )
        with (
            patch.object(init, "run_command", fake),
            contextlib.redirect_stdout(io.StringIO()),
        ):
            init.normalize_settings_endings(ROOT)
        return ["git", "restore", "--", ".claude/settings.json"] in fake.commands

    def test_line_ending_only_modification_is_restored(self):
        self.assertTrue(self.run_case(0, " M .claude/settings.json\n"))

    def test_real_edit_is_left_alone(self):
        self.assertFalse(self.run_case(1, " M .claude/settings.json\n"))

    def test_clean_file_is_left_alone(self):
        self.assertFalse(self.run_case(0, ""))


class BuildTests(unittest.TestCase):
    def test_build_runs_the_ci_gates_native_then_build(self):
        fake = FakeCommands()
        code, output, _ = run_main(["--build"], fake)
        self.assertEqual(0, code)
        self.assertEqual(
            [[BASH, "ci/gates.sh", "native"], [BASH, "ci/gates.sh", "build"]],
            fake.commands[-2:],
        )
        self.assertIn("MFTLib and solution built (Release)", output)
        self.assertNotIn("Next: ", output)

    def test_macos_build_runs_the_same_gates_and_reports_nothing_missing(self):
        fake = FakeCommands()
        code, output, _ = run_main(["--build"], fake, macos=True)
        self.assertEqual(0, code)
        self.assertEqual(
            [[BASH, "ci/gates.sh", "native"], [BASH, "ci/gates.sh", "build"]],
            fake.commands[-2:],
        )
        self.assertNotIn("Missing prerequisites", output)

    def test_native_failure_skips_the_solution_build(self):
        fake = FakeCommands({f"{BASH} ci/gates.sh native": completed(1)})
        code, _, errors = run_main(["--build"], fake)
        self.assertEqual(1, code)
        self.assertIn("MFTLib build failed.", errors)
        self.assertNotIn([BASH, "ci/gates.sh", "build"], fake.commands)

    def test_solution_failure_exits_one(self):
        fake = FakeCommands({f"{BASH} ci/gates.sh build": completed(1)})
        code, _, errors = run_main(["--build"], fake)
        self.assertEqual(1, code)
        self.assertIn("Solution build failed.", errors)

    def test_missing_bash_names_the_searched_path(self):
        with patch.object(
            init, "resolve_bash", side_effect=FileNotFoundError("no POSIX bash found")
        ):
            failure = init.build_prerequisite_failure(tools("pwsh"), windows=False)
        self.assertEqual("Cannot build: no POSIX bash found", failure)

    def test_windows_build_needs_pwsh(self):
        with patch.object(init, "resolve_bash", return_value=BASH):
            self.assertIn(
                "pwsh", init.build_prerequisite_failure(tools(), windows=True)
            )
            self.assertIsNone(
                init.build_prerequisite_failure(tools("pwsh"), windows=True)
            )
            self.assertIsNone(init.build_prerequisite_failure(tools(), windows=False))

    def test_missing_build_prerequisite_exits_one_after_the_restore(self):
        fake = FakeCommands()
        with patch.object(
            init, "build_prerequisite_failure", return_value="Cannot build: no bash"
        ):
            code, _, errors = run_main(["--build"], fake)
        self.assertEqual(1, code)
        self.assertIn("Cannot build: no bash", errors)
        self.assertIn(["dotnet", "restore", "git-wizard.slnx"], fake.commands)


class LauncherTests(unittest.TestCase):
    def test_init_sh_forwards_to_the_python_recipe(self):
        try:
            bash = resolve_bash()
        except FileNotFoundError:
            self.skipTest("no POSIX bash")
        result = subprocess.run(
            [bash, "init.sh", "--help"],
            cwd=ROOT,
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("--build", result.stdout)

    def test_init_sh_rejects_unknown_flags_with_status_two(self):
        try:
            bash = resolve_bash()
        except FileNotFoundError:
            self.skipTest("no POSIX bash")
        result = subprocess.run(
            [bash, "init.sh", "--bogus"],
            cwd=ROOT,
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(2, result.returncode)

    def scrubbed_launch(self, command):
        with tempfile.TemporaryDirectory() as empty:
            environment = {**os.environ, "PATH": empty}
            return subprocess.run(
                command,
                cwd=ROOT,
                env=environment,
                capture_output=True,
                text=True,
                check=False,
            )

    def test_init_sh_without_python_names_the_prerequisite(self):
        try:
            bash = resolve_bash()
        except FileNotFoundError:
            self.skipTest("no POSIX bash")
        result = self.scrubbed_launch([bash, "init.sh"])
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Python 3.10 or newer", result.stderr)

    def test_init_ps1_without_python_names_the_prerequisite(self):
        powershell = shutil.which("pwsh")
        if not powershell:
            self.skipTest("no pwsh")
        result = self.scrubbed_launch([powershell, "-NoProfile", "-File", "init.ps1"])
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Python 3.10 or newer", result.stdout + result.stderr)

    def test_init_ps1_continues_past_failing_python_candidate_in_windows_powershell(
        self,
    ):
        powershell = shutil.which("powershell")
        if not powershell:
            self.skipTest("no Windows PowerShell")
        with tempfile.TemporaryDirectory() as bin_dir:
            bin_path = Path(bin_dir)
            (bin_path / "python.cmd").write_text(
                "@echo off\r\necho Python was not found 1>&2\r\nexit /b 9009\r\n",
                encoding="ascii",
            )
            (bin_path / "python3.cmd").write_text(
                '@echo off\r\n"%TEST_PYTHON_EXECUTABLE%" %*\r\n',
                encoding="ascii",
            )
            environment = {
                **os.environ,
                "PATH": str(bin_path),
                "TEST_PYTHON_EXECUTABLE": sys.executable,
            }
            result = subprocess.run(
                [
                    powershell,
                    "-NoProfile",
                    "-ExecutionPolicy",
                    "Bypass",
                    "-File",
                    "init.ps1",
                ],
                cwd=ROOT,
                env=environment,
                capture_output=True,
                text=True,
                check=False,
            )
        self.assertEqual(1, result.returncode, result.stdout + result.stderr)
        self.assertIn("Cannot continue without the dotnet SDK.", result.stderr)
        self.assertNotIn("NativeCommandError", result.stdout + result.stderr)

    def test_windows_gates_vswhere_fallback_includes_all_products(self):
        # Guard the product filter even when no matching MSBuild is installed.
        script = (ROOT / "ci" / "windows-gates.ps1").read_text(encoding="utf-8")
        self.assertIn(
            "& $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild",
            script,
        )


if __name__ == "__main__":
    unittest.main()

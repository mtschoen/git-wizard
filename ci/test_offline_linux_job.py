"""Contracts that keep the Linux CI job off the public internet (schoen-lab#3353)."""

import json
import os
import re
import shlex
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock
from xml.etree import ElementTree

try:
    from . import bash_resolution, fake_executables
except ImportError:
    import bash_resolution
    import fake_executables

ROOT = Path(__file__).resolve().parents[1]
PROJECTS = ("GitWizard", "git-wizard", "GitWizardUI", "GitWizardUI.Screenshot", "GitWizardTests")
INSPECTION_CONSUMERS = ("GitWizardTests", "GitWizardUI.Screenshot")
INSPECTION_COMMAND = re.compile(r"jb inspectcode git-wizard\.slnx[^\r\n`]*")


def inspection_arguments(text):
    match = INSPECTION_COMMAND.search(text)
    if match is None:
        raise AssertionError("Missing InspectCode invocation")
    arguments = shlex.split(match.group(0))
    redirections = [index for index, argument in enumerate(arguments) if argument in (">", "2>")]
    return arguments[: redirections[0]] if redirections else arguments


def inspection_restore_properties():
    gate = (ROOT / "ci/windows-gates.ps1").read_text(encoding="utf-8")
    return [
        "-p:" + argument.removeprefix("--properties:")
        for argument in inspection_arguments(gate)
        if argument.startswith("--properties:")
    ]


def copy_restore_fixture(scratch):
    shutil.copy2(ROOT / "Directory.Build.props", scratch / "Directory.Build.props")
    expected_locks = {}
    for project in PROJECTS:
        (scratch / project).mkdir()
        project_file = f"{project}.csproj"
        shutil.copy2(ROOT / project / project_file, scratch / project / project_file)
        shutil.copy2(ROOT / project / "packages.lock.json", scratch / project / "packages.lock.json")
        expected_locks[project] = (scratch / project / "packages.lock.json").read_bytes()
    return expected_locks


def restore_unix_project(scratch, project, properties):
    nuget_packages = os.environ.get("NUGET_PACKAGES") or str(Path.home() / ".nuget" / "packages")
    return subprocess.run(
        [
            "dotnet",
            "restore",
            str(scratch / project / f"{project}.csproj"),
            "-p:OS=Unix",
            "-p:NuGetAudit=false",
            *properties,
            "--source",
            nuget_packages,
        ],
        capture_output=True,
        text=True,
        check=False,
    )


def restored_libraries(scratch, project):
    assets = scratch / project / "obj/project.assets.json"
    return json.loads(assets.read_text(encoding="utf-8"))["libraries"]


def linux_job_text():
    text = (ROOT / ".gitea/workflows/ci.yml").read_text(encoding="utf-8")
    start = text.index("  test-linux:")
    end = text.index("  test-windows:")
    return text[start:end]


class OfflineLinuxJobTests(unittest.TestCase):
    def test_test_project_rejects_wall_clock_calls(self):
        project = ROOT / "GitWizardTests"
        if sys.platform != "linux":
            self.skipTest("the Linux CI job runs this compile contract")
        if os.environ.get("GITHUB_EVENT_NAME") != "pull_request" and not (
            project / "bin/Release/net10.0/GitWizardTests.dll"
        ).is_file():
            self.skipTest("requires the Linux Release build; verified-tree CI reuses its results")

        with tempfile.TemporaryDirectory() as directory:
            scratch = Path(directory)
            (scratch / "WallClockProbe.cs").write_text(
                """using System.Diagnostics;

namespace GitWizardTests;

internal static class WallClockProbe
{
    internal static DateTime ReadClock() => DateTime.UtcNow;
    internal static TimeProvider ReadProvider() => TimeProvider.System;
    internal static Task Delay() => Task.Delay(TimeSpan.FromSeconds(1));
    internal static Task DelayMilliseconds() => Task.Delay(10);
    internal static Stopwatch StartTimer() => Stopwatch.StartNew();
    internal static NUnit.Framework.Constraints.DelayedConstraint DelayAssertion() => Is.True.After(5);
}
""",
                encoding="utf-8",
            )
            targets = scratch / "WallClockProbe.targets"
            targets.write_text(
                '<Project><ItemGroup Condition="\'$(MSBuildProjectName)\' == \'GitWizardTests\'">'
                '<Compile Include="$(MSBuildThisFileDirectory)WallClockProbe.cs" />'
                '</ItemGroup></Project>',
                encoding="utf-8",
            )
            result = subprocess.run(
                [
                    "dotnet", "build", str(project / "GitWizardTests.csproj"), "-c", "Release",
                    "--no-restore", "-t:Compile", "-p:BuildProjectReferences=false",
                    f"-p:CustomAfterMicrosoftCommonTargets={targets}",
                ],
                cwd=ROOT, capture_output=True, text=True, check=False,
            )
        output = result.stdout + result.stderr
        self.assertNotEqual(0, result.returncode, output)
        errors = re.findall(r"WallClockProbe\.cs\((\d+),\d+\): error RS0030:", output)
        self.assertEqual({"7", "8", "9", "10", "11", "12"}, set(errors), output)

    def test_jobs_on_the_linux_image_download_no_toolchain(self):
        workflow = (ROOT / ".gitea/workflows/ci.yml").read_text(encoding="utf-8")
        core = workflow[workflow.index("  test-core:") : workflow.index("  test-linux:")]
        for job in (core, linux_job_text()):
            self.assertNotIn("setup-dotnet", job)
            self.assertNotIn("apt-get", job)

    def test_linux_job_uploads_timings_on_main_pushes(self):
        job = linux_job_text()
        self.assertIn(
            "if: github.event_name == 'push' && github.ref == 'refs/heads/main'"
            " && steps.changed-files.outputs.skip_gates != 'true'"
            " && steps.verified.outputs.run_id == ''\n"
            "        continue-on-error: true",
            job,
        )
        self.assertIn("REPORTER_SHA: ${{ vars.TIMING_REPORT_SHA }}", job)
        ordered_steps = (
            "id: timing_fetch",
            "id: timing_start",
            "run: bash ci/gates.sh test",
            "if: always() && steps.timing_start.outcome == 'success'",
            "if: always() && steps.timing_report.outcome == 'success'",
        )
        positions = [job.find(step) for step in ordered_steps]
        self.assertNotIn(-1, positions)
        self.assertEqual(sorted(positions), positions)
        self.assertIn(
            "JOB_CONTEXT: ${{ github.workflow }} / Test (Linux)"
            " (${{ github.event_name }})",
            job,
        )
        self.assertIn("name: ci-timings-test-linux", job)

    def test_posix_publish_job_downloads_no_toolchain(self):
        text = (ROOT / ".gitea/workflows/release.yml").read_text(encoding="utf-8")
        job = text[text.index("  publish-posix:") : text.index("  publish-windows:")]
        self.assertNotIn("setup-dotnet", job)
        self.assertNotIn("apt-get", job)

    def test_linux_restores_run_in_locked_mode(self):
        gates = (ROOT / "ci/gates.sh").read_text(encoding="utf-8")
        self.assertIn("-p:RestoreLockedMode=true", gates)

    def _run_linux_gate(self, gate, scratch, log_file):
        bash = bash_resolution.resolve_bash()
        env = fake_executables.install(
            scratch / "bin",
            {
                "uname": "#!/usr/bin/env sh\necho Linux\n",
                "dotnet": "#!/usr/bin/env sh\n"
                "{\n"
                '  printf "CALL"\n'
                '  for arg in "$@"; do\n'
                '    printf "\\t%s" "$arg"\n'
                "  done\n"
                '  printf "\\n"\n'
                '} >> "$DOTNET_CALL_LOG"\n',
            },
            bash=bash,
            ceiling=scratch,
            base={**os.environ, "DOTNET_CALL_LOG": str(log_file)},
        )
        return subprocess.run(
            [bash, "ci/gates.sh", gate],
            cwd=ROOT,
            env=env,
            capture_output=True,
            text=True,
            check=False,
        )

    def test_shadowed_dotnet_fails_closed_before_gate_runs_issue_1063(self):
        with tempfile.TemporaryDirectory() as directory:
            scratch = Path(directory)
            shadow_bin = scratch / "shadow"
            shadow_bin.mkdir()
            marker = scratch / "shadow-ran"
            shadow_dotnet = shadow_bin / "dotnet"
            shadow_dotnet.write_text(
                f"#!/usr/bin/env sh\ntouch {shlex.quote(str(marker))}\nexit 97\n",
                encoding="utf-8",
                newline="\n",
            )
            shadow_dotnet.chmod(0o755)
            launcher = scratch / ("bash-launcher.cmd" if os.name == "nt" else "bash-launcher")
            real_bash = bash_resolution.resolve_bash()
            if os.name == "nt":
                launcher_source = (
                    f'@echo off\nset "PATH={shadow_bin};%PATH%"\n'
                    f'"{real_bash}" %*\n'
                )
            else:
                launcher_source = (
                    "#!/usr/bin/env bash\n"
                    f"export PATH={shlex.quote(str(shadow_bin))}:\"$PATH\"\n"
                    f"exec {shlex.quote(real_bash)} \"$@\"\n"
                )
            launcher.write_text(launcher_source, encoding="utf-8", newline="\n")
            launcher.chmod(0o755)

            with (
                mock.patch.object(bash_resolution, "resolve_bash", return_value=str(launcher)),
                self.assertRaisesRegex(AssertionError, r"shadow/dotnet.*not the fake"),
            ):
                self._run_linux_gate("restore", scratch, scratch / "dotnet-calls.log")

            self.assertFalse(marker.exists(), "the shadow dotnet must never run")

    def test_linux_restore_and_build_gates_invoke_dotnet_once_on_solution(self):
        cases = (
            ("restore", ["restore", "git-wizard.slnx", "-p:RestoreLockedMode=true"]),
            ("build", ["build", "git-wizard.slnx", "-c", "Release", "--no-restore"]),
        )
        for gate, expected_args in cases:
            with self.subTest(gate=gate), tempfile.TemporaryDirectory() as directory:
                scratch = Path(directory)
                log_file = scratch / "dotnet-calls.log"
                result = self._run_linux_gate(gate, scratch, log_file)
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
                calls = [
                    line.split("\t")[1:]
                    for line in log_file.read_text(encoding="utf-8").splitlines()
                    if line.startswith("CALL")
                ]
                self.assertEqual([expected_args], calls)

    def test_linux_native_build_directory_is_ignored_by_the_submodule_and_read_back(self):
        # The submodule must stay clean after the native gate, and every consumer reads the library from the
        # directory the gate builds into.
        directory = "external/MFTLib/build/linux"
        for path in ("ci/gates.sh", "Directory.Build.targets"):
            with self.subTest(path=path):
                self.assertIn(directory, (ROOT / path).read_text(encoding="utf-8"))
        gates = (ROOT / "ci/gates.sh").read_text(encoding="utf-8")
        self.assertIn(f"-B {directory} ", gates)
        submodule = ROOT / "external/MFTLib"
        if not (submodule / ".gitignore").is_file():
            self.skipTest("external/MFTLib is not checked out")
        ignored = subprocess.run(
            ["git", "-C", str(submodule), "check-ignore", "-q", "build/linux/libMFTLibNative.so"],
            capture_output=True,
            check=False,
        )
        self.assertEqual(0, ignored.returncode, "MFTLib's .gitignore must ignore build/linux")

    def test_lock_files_exist_for_every_solution_project(self):
        # Linux restores git-wizard.slnx in locked mode, so every project in it needs a lock file.
        solution = ElementTree.parse(ROOT / "git-wizard.slnx")
        projects = [element.attrib["Path"] for element in solution.iter("Project")]
        self.assertEqual(len(PROJECTS), len(projects))
        for project in projects:
            self.assertTrue((ROOT / Path(project).parent / "packages.lock.json").is_file(), project)

    def test_package_references_use_exact_versions_for_offline_publish(self):
        for project_file in ROOT.glob("*/*.csproj"):
            tree = ElementTree.parse(project_file)
            for reference in tree.iter("PackageReference"):
                self.assertNotIn("*", reference.attrib.get("Version", ""), project_file.name)

    def assert_tracked_locks_unchanged(self, scratch, expected_locks):
        for project, expected in expected_locks.items():
            self.assertEqual(expected, (scratch / project / "packages.lock.json").read_bytes(), project)

    def test_inspection_commands_share_non_mutating_release_restore(self):
        paths = ("ci/windows-gates.ps1", "AGENTS.md", "docs/ci-and-release.md")
        expected = [
            "jb",
            "inspectcode",
            "git-wizard.slnx",
            "--settings=git-wizard.slnx.DotSettings",
            "--severity=WARNING",
            "--no-updates",
            "--properties:Configuration=Release",
            "--properties:NuGetLockFilePath=obj/packages.lock.json",
        ]
        for path in paths:
            with self.subTest(path=path):
                command = inspection_arguments((ROOT / path).read_text(encoding="utf-8"))
                actual = [argument for argument in command if not argument.startswith("-o=")]
                self.assertEqual(expected, actual)

    def test_inspection_release_restore_preserves_tracked_lock_files(self):
        with tempfile.TemporaryDirectory() as directory:
            scratch = Path(directory).resolve()
            expected_locks = copy_restore_fixture(scratch)
            release_properties = inspection_restore_properties()
            for project in INSPECTION_CONSUMERS:
                result = restore_unix_project(scratch, project, release_properties)
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
                self.assert_tracked_locks_unchanged(scratch, expected_locks)

            for project in PROJECTS:
                self.assertTrue((scratch / project / "obj/packages.lock.json").is_file(), project)
            for project in ("GitWizardUI", *INSPECTION_CONSUMERS):
                self.assertNotIn("Avalonia.Diagnostics/11.2.8", restored_libraries(scratch, project), project)

            debug_properties = ["-p:Configuration=Debug", "-p:RestoreLockedMode=true"]
            for project in INSPECTION_CONSUMERS:
                result = restore_unix_project(scratch, project, debug_properties)
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
                self.assert_tracked_locks_unchanged(scratch, expected_locks)

            for project in ("GitWizardUI", *INSPECTION_CONSUMERS):
                self.assertIn("Avalonia.Diagnostics/11.2.8", restored_libraries(scratch, project), project)

    def test_windows_release_restore_leaves_tracked_lock_files_unchanged(self):
        with tempfile.TemporaryDirectory() as directory:
            scratch = Path(directory)
            shutil.copy2(ROOT / "Directory.Build.props", scratch / "Directory.Build.props")
            for project in ("GitWizard", "GitWizardUI"):
                (scratch / project).mkdir()
                shutil.copy2(ROOT / project / f"{project}.csproj", scratch / project / f"{project}.csproj")
                shutil.copy2(ROOT / project / "packages.lock.json", scratch / project / "packages.lock.json")
            nuget_packages = os.environ.get("NUGET_PACKAGES") or str(Path.home() / ".nuget" / "packages")
            result = subprocess.run(
                [
                    "dotnet",
                    "restore",
                    str(scratch / "GitWizardUI" / "GitWizardUI.csproj"),
                    "-p:OS=Windows_NT",
                    "-p:Configuration=Release",
                    "-p:NuGetAudit=false",
                    "--source",
                    nuget_packages,
                ],
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            for project in ("GitWizard", "GitWizardUI"):
                self.assertEqual(
                    (ROOT / project / "packages.lock.json").read_bytes(),
                    (scratch / project / "packages.lock.json").read_bytes(),
                    project,
                )


if __name__ == "__main__":
    unittest.main()

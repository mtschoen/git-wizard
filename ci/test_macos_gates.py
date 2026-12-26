"""Contracts for ci/gates.sh on a Mac, run as a Darwin host with stubs, and for the build files' macOS branch."""

import shutil
import subprocess
import unittest

from preflight_scratch import BASH, ROOT, ScratchDirectoryTestCase

LOCKED = "-p:RestoreLockedMode=true"
MANAGED_ARGUMENTS = ["-c", "Release", "-p:Platform=x64", "-p:EnableSourceLink=false"]
TEST_PROJECT = "GitWizardTests/GitWizardTests.csproj"


@unittest.skipUnless(BASH, "bash is required")
class MacosGateTests(ScratchDirectoryTestCase):
    def run_macos_gate(self, gate, **extra_environment):
        commands = ("cmake", "pwsh", "dotnet", "python3")
        result, invocations = self.run_gate_as("Darwin", gate, commands, **extra_environment)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        return invocations

    def test_native_builds_only_the_managed_assemblies_for_any_processor(self):
        self.assertEqual(
            [
                ["dotnet", "build", "external/MFTLib/MFTLib/MFTLib.csproj", *MANAGED_ARGUMENTS, LOCKED],
                [
                    "dotnet",
                    "build",
                    "external/MFTLib/MFTLibTestExtensions/MFTLibTestExtensions.csproj",
                    *MANAGED_ARGUMENTS,
                    LOCKED,
                    "-p:PlatformTarget=AnyCPU",
                ],
            ],
            self.run_macos_gate("native"),
        )

    def test_restore_is_locked_and_the_release_build_never_restores(self):
        # An implicit Release restore drops the Debug-only packages from GitWizardUI/packages.lock.json.
        self.assertEqual(
            [["dotnet", "restore", "git-wizard.slnx", LOCKED]], self.run_macos_gate("restore")
        )
        (self.directory / "commands.log").unlink()
        self.assertEqual(
            [["dotnet", "build", "git-wizard.slnx", "-c", "Release", "--no-restore"]],
            self.run_macos_gate("build"),
        )

    def test_test_gate_needs_no_platform_override(self):
        (invocation,) = self.run_macos_gate("test", CI_TEST_SCOPE="all", CI_TEST_SELECTION="full")
        self.assertEqual(["dotnet", "test", TEST_PROJECT, "-c", "Release", "--no-build"], invocation[:6])
        self.assertFalse([argument for argument in invocation if argument.startswith("-p:")])

    def test_coverage_gate_names_the_macos_measurement(self):
        results = self.directory / "results"
        results.mkdir()
        (results / "current-test-directory").write_text("test-run\n", encoding="utf-8")
        (invocation,) = self.run_macos_gate("coverage-gate")
        self.assertEqual("macos", invocation[invocation.index("--gate-measurement") + 1])


class TestProjectPlatformTargetTests(unittest.TestCase):
    def test_test_project_targets_x64_everywhere_except_macos(self):
        dotnet = shutil.which("dotnet")
        if not dotnet:
            self.skipTest("the .NET SDK is required")
        # The build files read the host through one property, so any host can evaluate the others. Without a
        # target the SDK builds for any processor.
        for host_is_macos, expected in (("false", "x64"), ("true", "")):
            with self.subTest(host_is_macos=host_is_macos):
                result = subprocess.run(
                    [
                        dotnet,
                        "msbuild",
                        TEST_PROJECT,
                        f"-p:GitWizardHostIsMacOS={host_is_macos}",
                        "-getProperty:PlatformTarget",
                    ],
                    cwd=ROOT,
                    capture_output=True,
                    text=True,
                    check=False,
                )
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
                self.assertEqual(expected, result.stdout.strip())


if __name__ == "__main__":
    unittest.main()

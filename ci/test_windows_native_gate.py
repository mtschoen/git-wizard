"""Contracts for the Windows native gate in ci/gates.sh, run as a Windows host with stubs."""

import unittest

from preflight_scratch import BASH, ScratchDirectoryTestCase


@unittest.skipUnless(BASH, "bash is required")
class WindowsNativeGateTests(ScratchDirectoryTestCase):
    def run_windows_gate(self, gate, **extra_environment):
        """Run one ci/gates.sh gate as a Windows host with logging pwsh and dotnet stubs."""
        return self.run_gate_as("MINGW64_NT", gate, ("pwsh", "dotnet"), **extra_environment)

    def native_configurations(self, invocations):
        configurations = []
        for command in invocations:
            if command[0] != "pwsh":
                continue
            self.assertEqual(
                ["pwsh", "-NoProfile", "-File", "ci/windows-gates.ps1", "native"],
                command[:5],
            )
            remainder = command[5:]
            if not remainder:
                configurations.append("Release")
            else:
                self.assertEqual(2, len(remainder), command)
                self.assertEqual("-Configuration", remainder[0], command)
                configurations.append(remainder[1])
        return configurations

    def test_windows_native_gate_builds_release_only(self):
        result, invocations = self.run_windows_gate("native")
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertEqual(["Release"], self.native_configurations(invocations))
        dotnet_calls = [command for command in invocations if command[0] == "dotnet"]
        self.assertEqual(
            [
                [
                    "dotnet",
                    "build",
                    "external/MFTLib/MFTLib/MFTLib.csproj",
                    "-c",
                    "Release",
                    "-p:Platform=x64",
                    "-p:EnableSourceLink=false",
                ],
                [
                    "dotnet",
                    "build",
                    "external/MFTLib/MFTLibTestExtensions/MFTLibTestExtensions.csproj",
                    "-c",
                    "Release",
                    "-p:Platform=x64",
                    "-p:EnableSourceLink=false",
                ],
            ],
            dotnet_calls,
        )

    def test_windows_aislop_gate_builds_debug_native_before_the_scan(self):
        # An empty tool directory stops ci/aislop-gate.sh at its unprepared-pin check,
        # which shows the Debug native build ran first without scanning anything.
        tool_directory = self.directory / "aislop-unprepared"
        tool_directory.mkdir()
        result, invocations = self.run_windows_gate(
            "aislop", AISLOP_TOOL_DIRECTORY=str(tool_directory)
        )
        output = result.stdout + result.stderr
        self.assertEqual(1, result.returncode, output)
        self.assertIn("is unavailable. Run: bash ci/aislop-gate.sh prepare", output)
        self.assertEqual(["Debug"], self.native_configurations(invocations))
        self.assertEqual(
            [], [command for command in invocations if command[0] == "dotnet"]
        )


if __name__ == "__main__":
    unittest.main()

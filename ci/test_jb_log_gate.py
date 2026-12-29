"""Contracts for ci/windows-gates.ps1 inspect: .NET 10 runtime isolation, missing-component checks, and log/SARIF gates."""

import json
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
FINDING_SARIF = '{"runs":[{"results":[{"ruleId":"DefaultStringComparerUsage"}]}]}'
WPF_NATIVE_DLL = Path("shared/Microsoft.WindowsDesktop.App/10.0.15/PresentationNative_cor3.dll")


def run_log_gate(*logs):
    return subprocess.run(
        [shutil.which("pwsh"), "-NoProfile", "-File", str(GATE), *map(str, logs)],
        capture_output=True,
        text=True,
        encoding="utf-8",
        check=False,
        creationflags=HIDDEN_WINDOW,
    )


def write_executable(path, content):
    path.write_text(content, encoding="utf-8")
    if os.name != "nt":
        path.chmod(path.stat().st_mode | stat.S_IEXEC)


def build_dotnet_fixture(
    directory,
    *,
    include_host=True,
    sdks=("10.0.402", "11.0.100"),
    incomplete_sdks=("10.0.201",),
    netcore_versions=("10.0.15", "11.0.0"),
    desktop_versions=("10.0.15", "11.0.0"),
):
    directory.mkdir(parents=True, exist_ok=True)
    if include_host:
        launcher_name = "dotnet.exe" if os.name == "nt" else "dotnet"
        write_executable(directory / launcher_name, "stub-dotnet-host\n")
        fxr = directory / "host" / "fxr" / "11.0.0"
        fxr.mkdir(parents=True, exist_ok=True)
        (fxr / ("hostfxr.dll" if os.name == "nt" else "libhostfxr.so")).write_text("fxr\n", encoding="utf-8")
    for version in incomplete_sdks:
        (directory / "sdk" / version).mkdir(parents=True, exist_ok=True)
    for version in sdks:
        sdk_directory = directory / "sdk" / version
        sdk_directory.mkdir(parents=True, exist_ok=True)
        (sdk_directory / "dotnet.dll").write_text("sdk\n", encoding="utf-8")
    frameworks = {
        "Microsoft.NETCore.App": netcore_versions,
        "Microsoft.WindowsDesktop.App": desktop_versions,
    }
    for framework, versions in frameworks.items():
        for version in versions:
            runtime_directory = directory / "shared" / framework / version
            runtime_directory.mkdir(parents=True, exist_ok=True)
            (runtime_directory / f"{framework}.deps.json").write_text("{}\n", encoding="utf-8")
    for version in netcore_versions:
        pack_directory = directory / "packs" / "Microsoft.NETCore.App.Ref" / version
        pack_directory.mkdir(parents=True, exist_ok=True)
        (pack_directory / "data").write_text("ref\n", encoding="utf-8")
    return directory


def write_jb_double(directory, options):
    script = directory / "jb-double.py"
    report_content = options.get("report_content", EMPTY_SARIF)
    exit_code = options.get("exit_code", 0)
    stdout_fixture = options.get("stdout_fixture")
    stderr_fixture = options.get("stderr_fixture")
    lines = [
        "import json, os, shutil, sys",
        "from pathlib import Path",
        "def names(path):",
        "    return sorted(entry.name for entry in path.iterdir()) if path.is_dir() else []",
        "observed = os.environ.get('JB_OBSERVED_STATE')",
        "if observed:",
        "    root = Path(os.environ['DOTNET_ROOT']) if os.environ.get('DOTNET_ROOT') else None",
        "    payload = {",
        "        'arguments': sys.argv[1:],",
        "        'dotnet_which': shutil.which('dotnet'),",
        "        'dotnet_env': {k: v for k, v in os.environ.items() if k.startswith('DOTNET_')},",
        "        'sdk': names(root / 'sdk') if root else [],",
        "        'netcore': names(root / 'shared' / 'Microsoft.NETCore.App') if root else [],",
        "        'desktop': names(root / 'shared' / 'Microsoft.WindowsDesktop.App') if root else [],",
        "        'packs_ref': names(root / 'packs' / 'Microsoft.NETCore.App.Ref') if root else [],",
        "        'fxr': names(root / 'host' / 'fxr') if root else [],",
        "    }",
        "    Path(observed).write_text(json.dumps(payload), encoding='utf-8')",
    ]
    if report_content is not None:
        lines.extend(
            [
                "report = next(a[3:] for a in sys.argv[1:] if a.startswith('-o='))",
                f"Path(report).write_text({report_content!r}, encoding='utf-8')",
            ]
        )
    if stdout_fixture is not None:
        lines.append(f"sys.stdout.write(Path({str(stdout_fixture)!r}).read_text(encoding='utf-8'))")
    if stderr_fixture is not None:
        lines.append(f"sys.stderr.write(Path({str(stderr_fixture)!r}).read_text(encoding='utf-8'))")
    lines.append(f"raise SystemExit({exit_code})")
    script.write_text("\n".join(lines) + "\n", encoding="utf-8")
    if os.name == "nt":
        launcher = directory / "jb.cmd"
        launcher.write_text(f'@"{sys.executable}" "{script}" %*\r\n', encoding="utf-8")
    else:
        launcher = directory / "jb"
        write_executable(launcher, f'#!/usr/bin/env sh\nexec "{sys.executable}" "{script}" "$@"\n')


def execute_inspect_gate(scratch, dotnet_root, *, results_directory=None, configured_results=None, **jb_options):
    stubs = scratch / "bin"
    stubs.mkdir(exist_ok=True)
    results = results_directory if results_directory is not None else scratch / "results"
    observed = scratch / "observed.json"
    observed.unlink(missing_ok=True)
    write_jb_double(stubs, jb_options)
    environment = {
        **os.environ,
        "JB_STUB_BIN": str(stubs),
        "JB_INSPECT_GATE": str(INSPECT_GATE),
        "JB_TEST_DOTNET_ROOT": str(dotnet_root),
        "JB_OBSERVED_STATE": str(observed),
        "CI_RESULTS_DIRECTORY": configured_results if configured_results is not None else str(results),
    }
    # Set PATH and DOTNET_ROOT* inside the session after pwsh starts so a global-tool
    # pwsh shim cannot shadow JB_STUB_BIN or fail its own host startup on broken roots.
    command = (
        "$arch = 'DOTNET_ROOT_' + [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToUpperInvariant(); "
        "$env:DOTNET_ROOT = $env:JB_TEST_DOTNET_ROOT; "
        "[Environment]::SetEnvironmentVariable($arch, $env:JB_TEST_DOTNET_ROOT); "
        "$env:DOTNET_MULTILEVEL_LOOKUP = '1'; "
        "$env:PATH = $env:JB_STUB_BIN + [IO.Path]::PathSeparator + $env:JB_TEST_DOTNET_ROOT + [IO.Path]::PathSeparator + $env:PATH; "
        "& $env:JB_INSPECT_GATE inspect; exit $LASTEXITCODE"
    )
    completed = subprocess.run(
        [shutil.which("pwsh"), "-NoProfile", "-Command", command],
        cwd=ROOT,
        env=environment,
        capture_output=True,
        text=True,
        encoding="utf-8",
        check=False,
        creationflags=HIDDEN_WINDOW,
    )
    state = json.loads(observed.read_text(encoding="utf-8")) if observed.is_file() else None
    return completed, state, results


@unittest.skipUnless(shutil.which("pwsh"), "pwsh is required for the InspectCode gate")
class JbLogGateTests(unittest.TestCase):
    def test_clean_log_passes(self):
        result = run_log_gate(FIXTURES / "jb-log-clean.txt")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_crashed_builtin_inspection_logged_as_logger_exception_passes(self):
        result = run_log_gate(FIXTURES / "jb-log-builtin-crash.txt")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_load_failure_that_also_prints_logger_exception_still_fails(self):
        result = run_log_gate(FIXTURES / "jb-log-load-failure-logger-exception.txt")
        self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn("Roslyn error ProviderInstantiation", result.stdout + result.stderr)

    def _assert_mixed_install_view(self, state, dotnet_root, results):
        self.assertIsNotNone(state)
        self.assertEqual(
            [argument for argument in state["arguments"] if not argument.startswith("-o=")],
            [
                "inspectcode",
                "git-wizard.slnx",
                "--settings=git-wizard.slnx.DotSettings",
                "--severity=WARNING",
                "--no-updates",
                "--properties:Configuration=Release",
                "--properties:NuGetLockFilePath=obj/packages.lock.json",
            ],
        )
        raw_dotnet_root = state["dotnet_env"]["DOTNET_ROOT"]
        self.assertTrue(Path(raw_dotnet_root).is_absolute(), state["dotnet_env"])
        view_root = Path(raw_dotnet_root).resolve()
        self.assertEqual(view_root.parent, Path(tempfile.gettempdir()).resolve())
        self.assertNotEqual(view_root, dotnet_root.resolve())
        root_variables = {}
        for key, value in state["dotnet_env"].items():
            if key.startswith("DOTNET_ROOT"):
                self.assertTrue(Path(value).is_absolute(), f"{key}={value}")
                root_variables[key] = Path(value).resolve()
        self.assertGreaterEqual(len(root_variables), 2, state["dotnet_env"])
        for value in root_variables.values():
            self.assertEqual(value, view_root)
        report_argument = next(argument[3:] for argument in state["arguments"] if argument.startswith("-o="))
        self.assertTrue(Path(report_argument).is_absolute(), report_argument)
        self.assertEqual(Path(report_argument).resolve(), (results / "jb-report.json").resolve())
        native_dll = Path(raw_dotnet_root) / WPF_NATIVE_DLL
        self.assertLess(len(str(native_dll)), 260, "WPF native DLL loading requires a pre-long-path Windows filename")
        self.assertEqual(state["dotnet_env"].get("DOTNET_MULTILEVEL_LOOKUP"), "0")
        self.assertTrue(Path(state["dotnet_which"]).is_absolute(), state["dotnet_which"])
        self.assertEqual(Path(state["dotnet_which"]).resolve().parent, view_root)
        self.assertEqual(state["sdk"], ["10.0.402"])
        self.assertEqual(state["netcore"], ["10.0.15"])
        self.assertEqual(state["desktop"], ["10.0.15"])
        self.assertEqual(state["packs_ref"], ["10.0.15"])
        self.assertEqual(state["fxr"], ["11.0.0"])
        self.assertFalse(view_root.exists(), "Temporary .NET 10 view must be removed after inspect")
        self.assertTrue((dotnet_root / "sdk" / "11.0.100" / "dotnet.dll").is_file())
        self.assertTrue(
            (dotnet_root / "shared" / "Microsoft.NETCore.App" / "11.0.0" / "Microsoft.NETCore.App.deps.json").is_file()
        )

    def test_mixed_install_exposes_only_dotnet_10_to_child_issue_734(self):
        artifacts = ROOT / "artifacts"
        artifacts.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory() as directory, tempfile.TemporaryDirectory(dir=artifacts) as relative_base:
            scratch = Path(directory)
            dotnet_root = build_dotnet_fixture(scratch / "dotnet-mixed")
            decoy = dotnet_root / ("jb.cmd" if os.name == "nt" else "jb")
            write_executable(decoy, "exit /b 99\r\n" if os.name == "nt" else "#!/usr/bin/env sh\nexit 99\n")
            relative_results = Path(relative_base) / "results"
            padding = max(0, 270 - len(str(scratch / "results")) - 42 - len(str(WPF_NATIVE_DLL)))
            long_results = scratch / ("r" * padding) / "results"
            cases = (
                ("absolute-results", long_results, str(long_results)),
                ("relative-results", relative_results, relative_results.relative_to(ROOT).as_posix()),
            )
            for name, results_directory, configured_results in cases:
                with self.subTest(case=name):
                    if name == "relative-results":
                        self.assertFalse(Path(configured_results).is_absolute(), configured_results)
                    result, state, results = execute_inspect_gate(
                        scratch,
                        dotnet_root,
                        results_directory=results_directory,
                        configured_results=configured_results,
                    )
                    output = result.stdout + result.stderr
                    self.assertEqual(result.returncode, 0, output)
                    self.assertIn("jb inspectcode: 0 finding(s)", output)
                    self._assert_mixed_install_view(state, dotnet_root, results)

    def test_suitable_dotnet_10_install_is_reused_directly(self):
        with tempfile.TemporaryDirectory() as directory:
            scratch = Path(directory)
            dotnet_root = build_dotnet_fixture(
                scratch / "dotnet-10-only",
                sdks=("8.0.425", "10.0.402"),
                incomplete_sdks=(),
                netcore_versions=("8.0.34", "10.0.15"),
                desktop_versions=("8.0.34", "10.0.15"),
            )
            decoy = dotnet_root / ("jb.cmd" if os.name == "nt" else "jb")
            write_executable(decoy, "exit /b 99\r\n" if os.name == "nt" else "#!/usr/bin/env sh\nexit 99\n")
            result, state, _ = execute_inspect_gate(scratch, dotnet_root)
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
            self.assertEqual(Path(state["dotnet_env"]["DOTNET_ROOT"]).resolve(), dotnet_root.resolve())
            self.assertEqual(state["dotnet_env"].get("DOTNET_MULTILEVEL_LOOKUP"), "0")
            self.assertEqual(Path(state["dotnet_which"]).resolve().parent, dotnet_root.resolve())

    def test_missing_dotnet_10_components_fail_without_launching_jb(self):
        cases = {
            "missing-root": lambda base: base / "does-not-exist",
            "missing-host": lambda base: build_dotnet_fixture(base, include_host=False),
            "missing-sdk-10": lambda base: build_dotnet_fixture(base, sdks=("11.0.100",), incomplete_sdks=("10.0.402",)),
            "sdk-below-floor": lambda base: build_dotnet_fixture(base, sdks=("10.0.303", "11.0.100"), incomplete_sdks=()),
            "missing-netcore-10": lambda base: build_dotnet_fixture(base, netcore_versions=("11.0.0",)),
            "missing-desktop-10": lambda base: build_dotnet_fixture(base, desktop_versions=("11.0.0",)),
        }
        for name, factory in cases.items():
            with self.subTest(case=name), tempfile.TemporaryDirectory() as directory:
                scratch = Path(directory)
                dotnet_root = factory(scratch / "dotnet")
                result, state, _ = execute_inspect_gate(scratch, dotnet_root)
                self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
                self.assertIsNone(state, f"jb must not launch when {name}")

    def test_stderr_analyzer_load_error_fails_and_names_the_assembly_issue_709(self):
        with tempfile.TemporaryDirectory() as directory:
            scratch = Path(directory)
            dotnet_root = build_dotnet_fixture(scratch / "dotnet-mixed")
            result, state, _ = execute_inspect_gate(
                scratch,
                dotnet_root,
                stdout_fixture=FIXTURES / "jb-log-clean.txt",
                stderr_fixture=FIXTURES / "jb-log-analyzer-load-error.txt",
            )
            self.assertNotEqual(result.returncode, 0, result.stdout + result.stderr)
            output = result.stdout + result.stderr
            self.assertIn("Microsoft.Bcl.AsyncInterfaces, Version=10.0.0.10", output)
            self.assertIn("::error::jb inspectcode could not load an analyzer:", output)
            self.assertFalse(Path(state["dotnet_env"]["DOTNET_ROOT"]).exists())

    def test_gate_propagates_tool_report_and_finding_failures_with_cleanup(self):
        cases = (
            ("nonzero-exit", {"exit_code": 3}, 3, None),
            ("missing-report", {"report_content": None}, None, "InspectCode wrote no SARIF report"),
            ("empty-report", {"report_content": ""}, None, "InspectCode wrote no SARIF report"),
            ("invalid-sarif", {"report_content": '{"runs":[{}]}'}, None, "Invalid InspectCode SARIF report"),
            ("finding-present", {"report_content": FINDING_SARIF}, 1, "DefaultStringComparerUsage"),
        )
        for name, options, expected_code, expected_text in cases:
            with self.subTest(case=name), tempfile.TemporaryDirectory() as directory:
                scratch = Path(directory)
                dotnet_root = build_dotnet_fixture(scratch / "dotnet-mixed")
                result, state, _ = execute_inspect_gate(scratch, dotnet_root, **options)
                output = result.stdout + result.stderr
                if expected_code is None:
                    self.assertNotEqual(result.returncode, 0, output)
                else:
                    self.assertEqual(result.returncode, expected_code, output)
                if expected_text is not None:
                    self.assertIn(expected_text, output)
                self.assertFalse(Path(state["dotnet_env"]["DOTNET_ROOT"]).exists())

    def test_gate_prints_finding_locations_through_shared_reader(self):
        two_findings = (FIXTURES / "jb-report-two-findings.sarif.json").read_text(encoding="utf-8")
        with tempfile.TemporaryDirectory() as directory:
            scratch = Path(directory)
            dotnet_root = build_dotnet_fixture(scratch / "dotnet-mixed")
            result, state, _ = execute_inspect_gate(
                scratch, dotnet_root, report_content=two_findings
            )
            output = result.stdout + result.stderr
            self.assertEqual(result.returncode, 1, output)
            self.assertIn("jb inspectcode: 2 finding(s)", output)
            self.assertIn("UnusedMember.Global", output)
            self.assertIn("GitWizard/Alpha.cs:12", output)
            self.assertIn("InconsistentNaming", output)
            self.assertIn("GitWizardUI/Beta.cs:34", output)
            self.assertFalse(Path(state["dotnet_env"]["DOTNET_ROOT"]).exists())


if __name__ == "__main__":
    unittest.main()

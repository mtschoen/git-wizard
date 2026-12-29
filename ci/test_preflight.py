"""Process-level contracts for the preflight CLI, without invoking toolchains."""

import io
import os
import platform
import subprocess
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from unittest.mock import patch

import fake_executables
import preflight
from bash_resolution import resolve_bash
from preflight_scratch import BASH, ROOT, ScratchDirectoryTestCase


@unittest.skipUnless(BASH, "bash is required")
class PreflightTests(ScratchDirectoryTestCase):
    def test_entry_point_declares_protocol(self):
        source = (ROOT / "tools/ci-preflight.sh").read_text()
        self.assertIn("# pr-crew-preflight-protocol: 1", source)

    def test_invalid_selection_fails(self):
        result = subprocess.run(
            [BASH, "tools/ci-preflight.sh", "--only", "unknown"],
            cwd=ROOT,
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(2, result.returncode, result.stdout + result.stderr)

    @unittest.skipUnless(
        platform.system() in ("Windows", "Linux"),
        "tools/ci-preflight.sh refuses hosts without a matching CI job",
    )
    def test_all_selected_gates_finish_after_failure(self):
        # A fake dotnet is the executable boundary; the actual dispatcher and
        # shared gate scripts must still run and aggregate their exit statuses.
        scratch = ROOT / "artifacts"
        scratch.mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=scratch) as directory:
            environment = fake_executables.install(
                directory,
                {"dotnet": '#!/usr/bin/env bash\necho fake-dotnet "$@"\nexit 7\n'},
                bash=BASH,
                ceiling=directory,
            )
            result = subprocess.run(
                [
                    BASH,
                    "tools/ci-preflight.sh",
                    "--only",
                    "format",
                    "--only",
                    "build",
                    "--only",
                    "test",
                ],
                cwd=ROOT,
                env=environment,
                capture_output=True,
                text=True,
                check=False,
            )
        self.assertEqual(1, result.returncode, result.stdout + result.stderr)
        self.assertIn("FAIL format", result.stdout)
        self.assertIn("FAIL build", result.stdout)
        self.assertIn("FAIL test", result.stdout)
        self.assertIn("trx;LogFileName=TestResults.trx", result.stdout)

    def test_unsupported_platform_is_refused(self):
        with patch.object(preflight.platform, "system", return_value="Darwin"):
            self.assertEqual(2, preflight.run(["--all"]))

    def test_windows_preflight_excludes_requires_admin_for_fast_and_full(self):
        arguments_file = self.directory / "arguments"
        environment = fake_executables.install(
            self.directory / "executables",
            {"dotnet": '#!/usr/bin/env bash\nprintf "%s\\n" "$@" > "$DOTNET_ARGUMENTS"\n'},
            bash=BASH,
            ceiling=self.directory,
        )
        environment["DOTNET_ARGUMENTS"] = str(arguments_file)
        environment.pop("CI_TEST_SCOPE", None)
        for selection, expected_filter in (
            (None, "Category!=Slow&Category!=RequiresAdmin"),
            ("full", "Category!=RequiresAdmin"),
        ):
            with self.subTest(selection=selection), patch.dict(
                os.environ, environment, clear=True
            ):
                os.environ.pop("CI_TEST_SELECTION", None)
                if selection is not None:
                    os.environ["CI_TEST_SELECTION"] = selection
                arguments_file.unlink(missing_ok=True)
                with (
                    patch.object(preflight.platform, "system", return_value="Windows"),
                    patch.object(preflight, "git", return_value="a" * 40),
                ):
                    self.assertEqual(0, preflight.run(["--only", "test"]))
                arguments = arguments_file.read_text().splitlines()
                filters = [
                    arguments[index + 1]
                    for index, argument in enumerate(arguments)
                    if argument == "--filter"
                ]
                self.assertEqual([expected_filter], filters)

    def test_gate_uses_environment_path_and_never_falls_back_to_bare_bash(self):
        for available in (True, False):
            with self.subTest(available=available):
                commands = []

                def resolve(*, search_path, available=available):
                    return resolve_bash(
                        search_path=search_path,
                        is_windows=True,
                        is_executable=lambda candidate: available,
                    )

                def execute(command, commands=commands, **arguments):
                    commands.append(command)
                    return subprocess.CompletedProcess(command, 0)

                with (
                    patch.dict(os.environ, {"PATH": "configured-bin"}),
                    patch.object(preflight.platform, "system", return_value="Windows"),
                    patch.object(preflight, "git", return_value="a" * 40),
                    patch.object(preflight, "resolve_bash", side_effect=resolve),
                    patch.object(preflight.subprocess, "run", side_effect=execute),
                ):
                    if available:
                        self.assertEqual(0, preflight.run(["--only", "format"]))
                    else:
                        with self.assertRaisesRegex(
                            FileNotFoundError, "configured-bin"
                        ):
                            preflight.run(["--only", "format"])
                self.assertEqual(
                    [
                        [
                            os.path.abspath("configured-bin/bash.exe"),
                            "ci/gates.sh",
                            "format",
                        ]
                    ]
                    if available
                    else [],
                    commands,
                )

    def test_failed_or_dirty_runs_never_stamp(self):
        for failure, dirty in ((True, False), (False, True)):
            with self.subTest(failure=failure, dirty=dirty):
                stamp = self.stamp
                stamp.write_text("stale")
                responses = {
                    ("rev-parse", "--git-path", "pr-crew/preflight-stamp.json"): str(
                        stamp
                    ),
                    ("rev-parse", "HEAD"): "a" * 40,
                    ("status", "--porcelain"): " M source.cs" if dirty else "",
                }
                with (
                    patch.object(preflight.platform, "system", return_value="Linux"),
                    patch.object(
                        preflight,
                        "git",
                        side_effect=lambda *arguments, responses=responses: responses[
                            arguments
                        ],
                    ),
                    patch.object(
                        preflight.subprocess,
                        "run",
                        return_value=subprocess.CompletedProcess([], int(failure)),
                    ),
                ):
                    self.assertEqual(int(failure), preflight.run(["--all"]))
                    self.assertFalse(stamp.exists())

    def test_host_contract_and_stamp_lifecycle(self):
        for host, skipped in (("Linux", {"inspect"}), ("Windows", set())):
            with self.subTest(host=host):
                stamp = self.stamp
                stamp.write_text("stale")
                head = "a" * 40

                def inspect_git(*arguments, stamp=stamp, head=head):
                    if arguments[0] == "status":
                        return ""
                    if "--git-path" in arguments:
                        return str(stamp)
                    return head

                executed = []

                def execute(command, stamp=stamp, executed=executed, **arguments):
                    self.assertFalse(stamp.exists())
                    self.assertEqual(BASH, command[0])
                    self.assertEqual("all", arguments["env"]["CONTRACT_SCOPE"])
                    executed.append(command[-1])
                    return subprocess.CompletedProcess(command, 0)

                with (
                    patch.dict(os.environ, {"CONTRACT_SCOPE": "platform"}),
                    patch.object(preflight.platform, "system", return_value=host),
                    patch.object(preflight, "git", side_effect=inspect_git),
                    patch.object(preflight.subprocess, "run", side_effect=execute),
                ):
                    self.assertEqual(0, preflight.run(["--changed-from", "main"]))
                    self.assertIn("coverage", executed)
                    self.assertEqual(set(preflight.GATES) - skipped, set(executed))
                    self.assertIn(head, stamp.read_text())
                    self.assertEqual(0, preflight.run(["--only", "contracts"]))
                    self.assertFalse(stamp.exists())

    def test_results_directory_is_reused_across_targeted_runs(self):
        results = self.directory / "results"
        observed = []

        def execute(command, **arguments):
            observed.append(Path(arguments["env"]["CI_RESULTS_DIRECTORY"]))
            return subprocess.CompletedProcess(command, 0)

        with (
            patch.object(preflight.platform, "system", return_value="Linux"),
            patch.object(
                preflight, "git", return_value=str(self.directory / "fallback-stamp")
            ),
            patch.object(preflight.subprocess, "run", side_effect=execute),
        ):
            self.assertEqual(0, preflight.run(["--only", "test"]))
            self.assertEqual(0, preflight.run(["--only", "coverage"]))
        self.assertEqual([results, results], observed)

        scripts = {
            "uname": "#!/usr/bin/env bash\necho Linux\n",
            "dotnet": '#!/usr/bin/env bash\nwhile [[ "$1" != --results-directory ]]; do shift; done\nmkdir -p "$2"\nreport=$(mktemp -d "$2/run-XXXXXXXX")\nprintf \'<coverage><packages><package><classes><class filename="sample.cs"><lines><line number="1" hits="%s"/></lines></class></classes></package></packages></coverage>\' "$COVERAGE_HITS" > "$report/coverage.cobertura.xml"\n',
        }
        environment = fake_executables.install(
            self.directory / "executables", scripts, bash=BASH, ceiling=self.directory
        )
        for hits in ("1", "0"):
            environment["COVERAGE_HITS"] = hits
            result = subprocess.run(
                [BASH, "ci/gates.sh", "test"],
                cwd=ROOT,
                env=environment,
                capture_output=True,
                text=True,
                check=False,
            )
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
            for gate, expected in (
                ("coverage", 0),
                ("coverage-gate", int(hits == "0")),
            ):
                result = subprocess.run(
                    [BASH, "ci/gates.sh", gate],
                    cwd=ROOT,
                    env=environment,
                    capture_output=True,
                    text=True,
                    check=False,
                )
                self.assertEqual(
                    expected, result.returncode, result.stdout + result.stderr
                )

    def test_missing_coverage_after_failed_test_is_skipped(self):
        for coverage_exists in (False, True):
            with self.subTest(coverage_exists=coverage_exists):
                results = self.directory / "results"
                (results / "test-historical").mkdir(parents=True, exist_ok=True)
                (results / "test-historical/coverage.cobertura.xml").write_text(
                    "<coverage/>"
                )
                (results / "current-test-directory").write_text("test-current\n")
                if coverage_exists:
                    (results / "test-current").mkdir(parents=True)
                    (results / "test-current/coverage.cobertura.xml").write_text(
                        "<coverage/>"
                    )
                executed = []

                def execute(command, executed=executed, **arguments):
                    executed.append(command[-1])
                    return subprocess.CompletedProcess(
                        command, int(command[-1] == "test")
                    )

                output = io.StringIO()
                with (
                    patch.object(preflight.platform, "system", return_value="Linux"),
                    patch.object(
                        preflight,
                        "git",
                        return_value=str(self.directory / "fallback-stamp"),
                    ),
                    patch.object(preflight.subprocess, "run", side_effect=execute),
                    redirect_stdout(output),
                ):
                    self.assertEqual(
                        1, preflight.run(["--only", "test", "--only", "coverage"])
                    )
                self.assertEqual(
                    ["test", "coverage"] if coverage_exists else ["test"], executed
                )
                self.assertEqual(
                    not coverage_exists,
                    "SKIP coverage: test failed and coverage input is missing"
                    in output.getvalue(),
                )
                self.assertEqual(
                    coverage_exists,
                    preflight.has_current_coverage(results.relative_to(ROOT)),
                )

    def test_stamp_override_does_not_touch_git_resolved_stamp(self):
        fallback = self.directory / "git-stamp.json"
        fallback.write_text("preserve")
        self.stamp.write_text("invalidate")
        with (
            patch.object(preflight.platform, "system", return_value="Linux"),
            patch.object(preflight, "git", return_value=str(fallback)),
            patch.object(
                preflight.subprocess,
                "run",
                return_value=subprocess.CompletedProcess([], 0),
            ),
        ):
            self.assertEqual(0, preflight.run(["--only", "format"]))
        self.assertTrue(fallback.exists(), "Git-resolved stamp was deleted")
        self.assertEqual("preserve", fallback.read_text())
        self.assertFalse(self.stamp.exists())


if __name__ == "__main__":
    unittest.main()

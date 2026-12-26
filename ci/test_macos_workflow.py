"""Contracts for the opt-in macOS test workflow: it can neither block a pull request nor queue without a runner."""

import subprocess
import tempfile
import unittest
from pathlib import Path

import fake_executables
from bash_resolution import resolve_bash
from test_ci_complete_job import load_yaml_module
from test_ci_job_routing import MANUAL, NIGHTLY, context, step
from workflow_expressions import evaluate

ROOT = Path(__file__).resolve().parents[1]
PROVISIONING = "Use the installed .NET SDK and a throwaway home"


class MacosWorkflowTests(unittest.TestCase):
    def setUp(self):
        yaml = load_yaml_module(self)
        self.workflow = yaml.safe_load((ROOT / ".gitea/workflows/macos-tests.yml").read_text(encoding="utf-8"))
        self.job = self.workflow["jobs"]["test-macos"]

    def test_only_a_schedule_or_a_person_starts_it(self):
        # YAML 1.1 reads the bare key `on` as true.
        self.assertEqual({"schedule", "workflow_dispatch"}, set(self.workflow[True]))
        self.assertEqual(["test-macos"], list(self.workflow["jobs"]))
        self.assertEqual(("Test (macOS)", "macos-latest"), (self.job["name"], self.job["runs-on"]))

    def test_it_is_off_until_the_switch_is_on_and_obeys_the_nightly_switch(self):
        for macos, nightly, on_schedule, on_dispatch in (
            ("", "", False, False),
            ("off", "", False, False),
            ("on", "", True, True),
            ("on", "off", False, True),
        ):
            values = {"vars.MACOS_CI": macos, "vars.NIGHTLY_CI": nightly}
            with self.subTest(**{name.removeprefix("vars."): value for name, value in values.items()}):
                self.assertEqual(on_schedule, evaluate(self.job["if"], context(NIGHTLY, **values)))
                self.assertEqual(on_dispatch, evaluate(self.job["if"], context(MANUAL, **values)))

    def test_it_runs_the_whole_suite_through_the_gates(self):
        gates = [entry["run"] for entry in self.job["steps"] if entry.get("run", "").startswith("bash ci/gates.sh ")]
        self.assertEqual([f"bash ci/gates.sh {gate}" for gate in ("native", "restore", "build", "test")], gates)
        self.assertEqual(
            {"CI_TEST_SCOPE": "all", "CI_TEST_SELECTION": "full", "CI_COLLECT_COVERAGE": "true"},
            step(self.job, "Test")["env"],
        )

    def test_results_survive_a_failure_and_coverage_is_advisory(self):
        upload = step(self.job, "Upload test results")
        self.assertEqual(("always()", "test-results-macos"), (upload["if"], upload["with"]["name"]))
        post = step(self.job, "Post coverage status and summary (advisory)")
        self.assertEqual(("always()", True), (post["if"], post["continue-on-error"]))
        for argument in ("--advisory", "--context pr-crew/coverage-macos", "--runner-os macOS"):
            self.assertIn(argument, post["run"])

    def test_provisioning_keeps_the_sdk_and_package_cache_and_replaces_the_home(self):
        bash = resolve_bash()
        script = step(self.job, PROVISIONING)["run"]
        for installed in (True, False):
            with self.subTest(sdk_installed=installed), tempfile.TemporaryDirectory() as directory:
                scratch = Path(directory)
                home = scratch / "home"
                scripts = {"dotnet": "#!/usr/bin/env bash\n"} if installed else {}
                environment = fake_executables.install(home / ".dotnet", scripts, bash=bash, ceiling=scratch)
                environment.pop("NUGET_PACKAGES", None)
                environment |= {
                    "HOME": home.as_posix(),
                    "RUNNER_TEMP": scratch.as_posix(),
                    "GITHUB_ENV": (scratch / "environment").as_posix(),
                    "GITHUB_PATH": (scratch / "path").as_posix(),
                }
                result = subprocess.run(
                    [bash, "-c", script], env=environment, capture_output=True, text=True, check=False
                )
                if not installed:
                    self.assertEqual(1, result.returncode)
                    self.assertIn("Runner provisioning bug", result.stderr)
                    continue
                self.assertEqual(0, result.returncode, result.stderr)
                # Git Bash on Windows hands the script HOME as /c/..., not the C:/... spelling set above.
                bash_home = subprocess.run(
                    [bash, "-c", 'printf %s "$HOME"'], env=environment, capture_output=True, text=True, check=True
                ).stdout
                sdk = f"{bash_home}/.dotnet"
                self.assertEqual(f"{sdk}\n", (scratch / "path").read_text())
                exported = dict(line.split("=", 1) for line in (scratch / "environment").read_text().splitlines())
                self.assertEqual(sdk, exported["DOTNET_ROOT"])
                self.assertEqual(f"{bash_home}/.nuget/packages", exported["NUGET_PACKAGES"])
                self.assertTrue(exported["HOME"].startswith(f"{scratch.as_posix()}/home."))
                self.assertTrue(exported["GITWIZARD_HOME"].startswith(exported["HOME"]))


if __name__ == "__main__":
    unittest.main()

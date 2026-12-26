"""Contracts for ci.yml's platform-agnostic core, its per-OS satellites and their switches."""

import re
import subprocess
import tempfile
import tomllib
import unittest
from pathlib import Path

import fake_executables
from bash_resolution import resolve_bash
from test_ci_complete_job import workflow_jobs
from workflow_expressions import evaluate

ROOT = Path(__file__).resolve().parents[1]
TEST_JOBS = ("test-core", "test-linux", "test-windows")
SATELLITES = {"test-linux": "vars.LINUX_CI", "test-windows": "vars.WINDOWS_CI"}
PULL_REQUEST = ("pull_request", "refs/pull/1/head")
TRAIN = ("push", "refs/heads/pr-crew/merge-train/1")
MAIN = ("push", "refs/heads/main")
NIGHTLY = ("schedule", "refs/heads/main")
MANUAL = ("workflow_dispatch", "refs/heads/main")
BEFORE_LANDING = (PULL_REQUEST, TRAIN, MAIN)
FULL = (NIGHTLY, MANUAL)
EXPRESSION = re.compile(r"\$\{\{ (.*?) \}\}")


def context(event, **overrides):
    values = {
        "github.event_name": event[0],
        "github.ref": event[1],
        "steps.changed-files.outputs.skip_gates": "false",
        "steps.verified.outputs.run_id": "",
        "runner.os": "Linux",
        "vars.WINDOWS_CI": "",
        "vars.LINUX_CI": "",
        "vars.NIGHTLY_CI": "",
    }
    return values | overrides


def render(template, values):
    """Replace every `${{ }}` expression of a workflow string with its value."""
    return EXPRESSION.sub(lambda match: str(evaluate(match.group(1), values)), str(template))


def step(job, name):
    matches = [entry for entry in job["steps"] if entry.get("name") == name]
    if len(matches) != 1:
        raise AssertionError(f"expected one step named {name!r}, found {len(matches)}")
    return matches[0]


def runs(condition, values):
    return bool(evaluate(condition.replace("always() && ", ""), values))


class TestJobRoutingTests(unittest.TestCase):
    def setUp(self):
        self.jobs = workflow_jobs(self)

    def test_names_and_labels(self):
        self.assertEqual(
            ["Test (core)", "Test (Linux)", "Test (Windows)"],
            [self.jobs[job]["name"] for job in TEST_JOBS],
        )
        self.assertEqual("platform-agnostic", self.jobs["test-core"]["runs-on"])
        self.assertEqual("windows-latest", self.jobs["test-windows"]["runs-on"])
        for events, label in ((BEFORE_LANDING, "linux-light"), (FULL, "ubuntu-latest")):
            for event in events:
                with self.subTest(event=event):
                    self.assertEqual(label, render(self.jobs["test-linux"]["runs-on"], context(event)))

    def test_core_runs_before_and_at_landing_whatever_the_switches_say(self):
        condition = self.jobs["test-core"]["if"]
        switches = {"vars.LINUX_CI": "off", "vars.WINDOWS_CI": "off", "vars.NIGHTLY_CI": "off"}
        for event in BEFORE_LANDING + FULL:
            with self.subTest(event=event):
                self.assertEqual(event in BEFORE_LANDING, evaluate(condition, context(event, **switches)))

    def test_each_switch_skips_only_its_own_satellite(self):
        for event in BEFORE_LANDING + FULL:
            for switch in SATELLITES.values():
                for job, own_switch in SATELLITES.items():
                    with self.subTest(event=event, switch=switch, job=job):
                        condition = self.jobs[job]["if"]
                        self.assertTrue(evaluate(condition, context(event)))
                        self.assertEqual(
                            switch != own_switch, evaluate(condition, context(event, **{switch: "off"}))
                        )
        for job in SATELLITES:
            self.assertFalse(evaluate(self.jobs[job]["if"], context(NIGHTLY, **{"vars.NIGHTLY_CI": "off"})))
            self.assertTrue(evaluate(self.jobs[job]["if"], context(MANUAL, **{"vars.NIGHTLY_CI": "off"})))

    def test_scopes_split_the_suite_before_landing_and_stay_whole_at_night(self):
        for job in TEST_JOBS:
            environment = step(self.jobs[job], "Test")["env"]
            for event in BEFORE_LANDING + (() if job == "test-core" else FULL):
                with self.subTest(job=job, event=event):
                    actual = {name: render(value, context(event)) for name, value in environment.items()}
                    scope = "core" if job == "test-core" else "os-specific"
                    collects = job == "test-core" and event != MAIN
                    if event in FULL:
                        scope, collects = "all", True
                    self.assertEqual(
                        {
                            "CI_TEST_SCOPE": scope,
                            "CI_TEST_SELECTION": "full" if event in FULL else "fast",
                            "CI_COLLECT_COVERAGE": str(collects).lower(),
                        },
                        actual,
                    )

    def test_satellites_report_coverage_only_from_the_whole_suite(self):
        for job in SATELLITES:
            for name in ("Post coverage status", "Upload coverage report", "Coverage gate"):
                entry = step(self.jobs[job], name)
                self.assertNotIn("continue-on-error", entry)
                for event in BEFORE_LANDING + FULL:
                    with self.subTest(job=job, step=name, event=event):
                        self.assertEqual(event in FULL, runs(entry["if"], context(event)))
            self.assertEqual("bash ci/gates.sh coverage-gate", step(self.jobs[job], "Coverage gate")["run"])
            self.assertNotIn("--advisory", step(self.jobs[job], "Post coverage status")["run"])

    def test_core_posts_advisory_coverage_naming_its_runner(self):
        core = self.jobs["test-core"]
        post = step(core, "Post coverage status and summary")
        for argument in ("--advisory", "--summary", '--runner-os "$RUNNER_OS"'):
            self.assertIn(argument, post["run"])
        self.assertNotIn("--context", post["run"])
        for entry in (post, step(core, "Upload coverage report")):
            self.assertIs(True, entry["continue-on-error"])
            self.assertTrue(runs(entry["if"], context(PULL_REQUEST)))
            self.assertTrue(runs(entry["if"], context(TRAIN)))
            self.assertFalse(runs(entry["if"], context(MAIN)))
        self.assertNotIn("outputs", core)

    def test_artifact_names_are_unique_and_the_core_names_its_runner_in_timings(self):
        names = [
            entry["with"]["name"]
            for job in self.jobs.values()
            for entry in job["steps"]
            if "gitea-upload-artifact@" in entry.get("uses", "")
        ]
        self.assertEqual(len(names), len(set(names)))
        for name in ("test-results-core", "test-results-linux", "test-results-windows", "coverage-cobertura-core"):
            self.assertIn(name, names)
        core = self.jobs["test-core"]
        self.assertEqual(
            "ci-timings-core-${{ steps.host.outputs.runner_os_slug }}",
            step(core, "Upload test timings")["with"]["name"],
        )
        for job in ("test-core", "test-linux"):
            self.assertEqual(
                f"${{{{ github.workflow }}}} / {self.jobs[job]['name']} (${{{{ github.event_name }}}})",
                step(self.jobs[job], "Write test timings even if tests failed")["env"]["JOB_CONTEXT"],
            )

    def test_core_runs_every_step_on_either_operating_system(self):
        core = self.jobs["test-core"]
        for entry in core["steps"]:
            with self.subTest(step=entry["name"]):
                self.assertEqual("run" in entry, entry.get("shell") == "bash")
                self.assertNotRegex(entry.get("run", ""), r"(?m)^\s*python3? ")
        setup = step(core, "Setup MSBuild (Windows)")
        self.assertTrue(runs(setup["if"], context(PULL_REQUEST, **{"runner.os": "Windows"})))
        self.assertFalse(runs(setup["if"], context(PULL_REQUEST)))
        names = [entry["name"] for entry in core["steps"]]
        self.assertLess(names.index(setup["name"]), names.index("Build MFTLib (native + managed)"))

    def test_core_selects_the_python_command_of_its_runner(self):
        bash = resolve_bash()
        script = step(self.jobs["test-core"], "Describe the runner")["run"]
        for runner_os, python, slug in (("Linux", "python3", "linux"), ("Windows", "python", "windows")):
            with self.subTest(runner_os=runner_os), tempfile.TemporaryDirectory() as directory:
                scratch = Path(directory)
                environment = fake_executables.install(scratch / "executables", {}, bash=bash, ceiling=scratch)
                environment |= {
                    "RUNNER_OS": runner_os,
                    "GITHUB_ENV": (scratch / "environment").as_posix(),
                    "GITHUB_OUTPUT": (scratch / "output").as_posix(),
                }
                subprocess.run([bash, "-c", script], env=environment, check=True)
                self.assertEqual(f"PYTHON_COMMAND={python}\n", (scratch / "environment").read_text())
                self.assertEqual(f"runner_os_slug={slug}\n", (scratch / "output").read_text())

    def test_pr_crew_label_map_covers_every_test_context(self):
        configuration = tomllib.loads((ROOT / ".pr-crew.toml").read_text(encoding="utf-8"))
        labels = configuration["ci"]["runner_labels"]
        for event in (PULL_REQUEST, TRAIN):
            for job in TEST_JOBS:
                with self.subTest(job=job, event=event[0]):
                    self.assertEqual(
                        render(self.jobs[job]["runs-on"], context(event)),
                        labels[f"CI / {self.jobs[job]['name']} ({event[0]})"],
                    )
        self.assertEqual(
            {render(job["runs-on"], context(PULL_REQUEST)) for job in self.jobs.values()} - {"ubuntu-latest"},
            set(labels["CI / CI complete (pull_request)"]),
        )
        names = {job.get("name", identifier) for identifier, job in self.jobs.items()}
        for mapped in labels:
            self.assertIn(re.fullmatch(r"CI / (.*) \((?:pull_request|push)\)", mapped).group(1), names)


if __name__ == "__main__":
    unittest.main()

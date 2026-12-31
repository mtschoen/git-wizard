"""Contracts for the aislop workflow: the gate carries the retired format and InspectCode checks and runs nightly."""

import unittest
from pathlib import Path

import workflow_expressions
from test_ci_complete_job import load_yaml_module

ROOT = Path(__file__).resolve().parents[1]
NIGHTLY_GUARD = "github.event_name != 'schedule' || vars.NIGHTLY_CI != 'off'"
LINUX_IMAGE_PATHS = ("/usr/local/share/fleet-runner/image.env", "/opt/fleet")
LINUX_CLAUSE = "runner.os == 'Linux'"


def read_lines(relative):
    return (ROOT / relative).read_text(encoding="utf-8").splitlines()


def job_block(lines, name):
    start = lines.index(f"  {name}:")
    following = [
        index
        for index in range(start + 1, len(lines))
        if lines[index].startswith("  ") and not lines[index].startswith("   ") and lines[index].endswith(":")
    ]
    return lines[start : following[0] if following else len(lines)]


class AislopWorkflowTests(unittest.TestCase):
    def test_only_pull_requests_select_the_reduced_tier(self):
        lines = read_lines(".gitea/workflows/aislop.yml")
        triggers = lines[lines.index("on:") + 1 : lines.index("concurrency:")]
        self.assertEqual(
            ["  pull_request:", "  push:", "  schedule:", "  workflow_dispatch:"],
            [line for line in triggers if line.startswith("  ") and not line.startswith("   ")],
        )
        self.assertIn("    branches: [main, 'pr-crew/merge-train/**']", triggers)
        step = lines.index("      - name: aislop quality gate")
        self.assertIn(
            "          AISLOP_TIER: ${{ github.event_name == 'pull_request' && 'pull-request' || 'full' }}",
            lines[step:],
        )

    def test_the_single_job_runs_nightly_on_any_runner_and_honors_the_nightly_switch(self):
        lines = read_lines(".gitea/workflows/aislop.yml")
        self.assertIn("  schedule:", lines)
        self.assertEqual(1, sum(1 for line in lines if line.startswith("    - cron: ")))
        self.assertNotIn("  quality-gate-linux:", lines)
        gate = job_block(lines, "quality-gate")
        self.assertIn(f"    if: {NIGHTLY_GUARD}", gate)
        self.assertIn("    runs-on: platform-agnostic-light", gate)

    def test_steps_reading_linux_image_paths_run_only_on_linux(self):
        yaml = load_yaml_module(self)
        image_steps = 0
        for workflow in sorted((ROOT / ".gitea/workflows").glob("*.yml")):
            jobs = yaml.safe_load(workflow.read_text(encoding="utf-8"))["jobs"]
            for job_id, job in jobs.items():
                for step in job.get("steps", []):
                    if not any(path in step.get("run", "") for path in LINUX_IMAGE_PATHS):
                        continue
                    image_steps += 1
                    with self.subTest(workflow=workflow.name, job=job_id, step=step.get("name")):
                        condition = step.get("if", "")
                        self.assertNotIn("||", condition)
                        self.assertIn(LINUX_CLAUSE, [clause.strip() for clause in condition.split("&&")])
        self.assertGreater(image_steps, 0)

    def test_config_opts_into_the_checks_ci_retired(self):
        config = read_lines(".aislop/config.yml")
        self.assertEqual(1, config.count("    jbExcludeTypes: []"))
        self.assertEqual(1, config.count("    subcommands: [whitespace, style, analyzers]"))

    def test_script_lint_verdicts_issue_1136(self):
        for workflow, job, command, advisory in (
            ("aislop.yml", "quality-gate", "ruff", False),
            ("ci.yml", "test-windows", "powershell-lint", False),
            ("ci.yml", "test-linux", "shellcheck", True),
        ):
            with self.subTest(command=command):
                lines = job_block(read_lines(f".gitea/workflows/{workflow}"), job)
                invocation = f"        run: bash ci/gates.sh {command}"
                self.assertIn(invocation, lines)
                run = lines.index(invocation)
                start = max(index for index in range(run) if lines[index].startswith("      - name:"))
                self.assertEqual(advisory, "        continue-on-error: true" in lines[start:run])
        self.assertNotIn("ci/gates.sh powershell-lint", "\n".join(read_lines(".gitea/workflows/aislop.yml")))

    def test_config_enables_architecture_and_dependency_audit_with_all_rules(self):
        config = read_lines(".aislop/config.yml")
        engines_start = config.index("engines:")
        engines_end = next(
            (i for i in range(engines_start + 1, len(config)) if config[i] and not config[i].startswith((" ", "#"))),
            len(config),
        )
        security_start = config.index("security:")
        security_end = next(
            (i for i in range(security_start + 1, len(config)) if config[i] and not config[i].startswith((" ", "#"))),
            len(config),
        )
        self.assertEqual(1, config[engines_start:engines_end].count("  architecture: true"))
        self.assertEqual(1, config[security_start:security_end].count("  audit: true"))

        rules = read_lines(".aislop/rules.yml")
        expected_rules = [
            "ui-declares-no-pinvoke",
            "ui-never-references-linux-interop",
            "core-and-cli-never-reference-the-ui",
            "core-project-is-a-leaf",
            "core-and-cli-projects-do-not-reference-the-ui",
        ]
        for rule_name in expected_rules:
            self.assertEqual(1, rules.count(f"  - name: {rule_name}"), rule_name)

    def test_ci_workflow_no_longer_runs_the_retired_steps(self):
        text = chr(10).join(read_lines(".gitea/workflows/ci.yml"))
        for retired in (
            "ci/gates.sh format",
            "windows-gates.ps1 inspect",
            "JetBrains InspectCode",
            "Select runner-provisioned jb",
        ):
            self.assertNotIn(retired, text)

    def test_stable_checkout_runs_only_for_macos_and_windows_full_tier(self):
        yaml = load_yaml_module(self)
        workflow = yaml.safe_load((ROOT / ".gitea/workflows/aislop.yml").read_text(encoding="utf-8"))
        steps = {step["name"]: step for step in workflow["jobs"]["quality-gate"]["steps"] if "name" in step}
        stable_name = "aislop quality gate (stable checkout)"
        self.assertIn(stable_name, steps)
        stable_step = steps[stable_name]
        self.assertEqual("bash", stable_step.get("shell"))
        self.assertEqual("bash ci/aislop-gate.sh stable-full", stable_step.get("run", "").strip())
        self.assertEqual(
            {"REPORT": "${{ runner.temp }}/aislop-report.json", "AISLOP_TIER": "full"},
            stable_step.get("env"),
        )

        win_build = "Build MFTLib (native Release + Debug, managed Release) (Windows)"
        unix_build = "Build MFTLib (Linux and macOS)"
        per_step_shared = (
            "Restore (full solution)",
            "Build C#-capable aislop (pinned fork commit)",
            "aislop quality gate",
        )
        all_gate_steps = (win_build, unix_build, *per_step_shared, stable_name)

        for os_name in ("Linux", "macOS", "Windows"):
            for event in ("pull_request", "push", "schedule", "workflow_dispatch"):
                for verified_id in ("", "12345"):
                    ctx = {
                        "runner.os": os_name,
                        "github.event_name": event,
                        "steps.verified.outputs.run_id": verified_id,
                    }
                    selected = {
                        name
                        for name in all_gate_steps
                        if workflow_expressions.evaluate(steps[name]["if"], ctx)
                    }
                    if verified_id:
                        expected = set()
                    elif os_name in ("macOS", "Windows") and event != "pull_request":
                        expected = {stable_name}
                    else:
                        build_step = win_build if os_name == "Windows" else unix_build
                        expected = {build_step, *per_step_shared}
                    with self.subTest(os=os_name, event=event, verified=verified_id):
                        self.assertEqual(expected, selected)


if __name__ == "__main__":
    unittest.main()

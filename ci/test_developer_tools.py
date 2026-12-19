"""Contracts for repository developer tools, inventory, and syntax checks."""

import os
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

from bash_resolution import resolve_bash
from developer_tools import script_paths, validate_inventory
from test_ci_complete_job import workflow_jobs

ROOT = Path(__file__).resolve().parents[1]
SCREENSHOT_STEPS = ("Generate headless screenshot", "Upload screenshot")


_EXPRESSION_TOKEN = re.compile(r"\s+|==|!=|&&|\|\||[()]|'[^']*'|[A-Za-z0-9_.-]+")


def _expression_tokens(source):
    tokens, position = [], 0
    for match in _EXPRESSION_TOKEN.finditer(source):
        if match.start() != position:
            raise ValueError(f"Unrecognized token at {position}")
        position = match.end()
        if not match.group().isspace():
            tokens.append(match.group())
    if position != len(source):
        raise ValueError(f"Unrecognized token at {position}")
    return tokens


def _evaluate_expression(source, context):
    tokens, index = _expression_tokens(source), 0

    def primary():
        nonlocal index
        if index >= len(tokens):
            raise ValueError("Unexpected end of expression")
        token = tokens[index]
        index += 1
        if token == "(":
            value = parse(2)
            if index >= len(tokens) or tokens[index] != ")":
                raise ValueError("Expected closing parenthesis")
            index += 1
            return value
        if len(token) >= 2 and token[0] == "'" and token[-1] == "'":
            return token[1:-1]
        if token in context:
            return context[token]
        raise ValueError(f"Unexpected token or unknown context: {token}")

    def parse(level):
        nonlocal index
        left = primary() if level == 0 else parse(level - 1)
        if level == 0:
            if index < len(tokens) and tokens[index] in ("==", "!="):
                operator = tokens[index]
                index += 1
                right = primary()
                return (left == right) if operator == "==" else (left != right)
            if isinstance(left, bool):
                return left
            raise ValueError("Expected comparison")
        operator = "&&" if level == 1 else "||"
        while index < len(tokens) and tokens[index] == operator:
            index += 1
            right = parse(level - 1)
            left = (left and right) if operator == "&&" else (left or right)
        return left

    result = parse(2)
    if index != len(tokens):
        raise ValueError("Trailing tokens")
    return result


class DeveloperToolsTests(unittest.TestCase):
    def test_repository_inventory(self):
        validate_inventory(ROOT)

    def test_inventory_rejects_drift(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "scripts/nested").mkdir(parents=True)
            (root / "docs").mkdir()
            (root / "scripts/nested/tool.py").write_text("pass\n")
            document = root / "docs/maintained-developer-tools.md"
            row = "| `scripts/nested/tool.py` | Purpose | Developer | Parse |\n"
            for body, message in (
                ("", "unlisted"),
                (row + row, "duplicate"),
                (
                    row + "| `scripts/gone.sh` | Purpose | Developer | Parse |\n",
                    "stale",
                ),
                ("| `scripts/nested/tool.py` | Purpose | | Parse |\n", "incomplete"),
            ):
                with self.subTest(message=message):
                    document.write_text(body)
                    with self.assertRaisesRegex(ValueError, message):
                        validate_inventory(root)
            document.write_text(row)
            validate_inventory(root)
            self.assertEqual({"scripts/nested/tool.py"}, script_paths(root))

    def test_shell_and_python_syntax(self):
        bash = resolve_bash()
        with tempfile.TemporaryDirectory() as cache:
            for relative in sorted(script_paths(ROOT)):
                path = ROOT / relative
                if path.suffix.lower() == ".sh":
                    command = [bash, "-n", str(path)]
                elif path.suffix.lower() == ".py":
                    command = [
                        sys.executable,
                        "-X",
                        f"pycache_prefix={cache}",
                        "-m",
                        "py_compile",
                        str(path),
                    ]
                else:
                    continue
                with self.subTest(path=relative):
                    result = subprocess.run(
                        command, capture_output=True, text=True, check=False
                    )
                    self.assertEqual(
                        0, result.returncode, result.stdout + result.stderr
                    )

    def require_powershell(self):
        executable = shutil.which("pwsh")
        if not executable and os.name == "nt":
            self.fail("Windows contracts require PowerShell 7 on PATH")
        if not executable:
            self.skipTest(
                "PowerShell syntax and helper checks are enforced by Windows CI"
            )
        return executable

    def test_powershell_tools(self):
        executable = self.require_powershell()
        result = subprocess.run(
            [
                executable,
                "-NoProfile",
                "-NonInteractive",
                "-File",
                str(ROOT / "ci/check-developer-tools.ps1"),
            ],
            capture_output=True,
            text=True,
            check=False,
        )
        output = result.stdout + result.stderr
        self.assertEqual(0, result.returncode, output)
        self.assertIn("Portable cli-verb-matrix self-tests passed", output)
        windows_markers = (
            "Windows job-object self-tests passed",
            "Windows .cmd integration self-test passed",
        )
        skip_markers = (
            "SKIP: Windows job-object assertions require Windows",
            "SKIP: .cmd integration assertion requires Windows",
        )
        if os.name == "nt":
            for marker in windows_markers:
                self.assertIn(marker, output)
            for marker in skip_markers:
                self.assertNotIn(marker, output)
        else:
            for marker in windows_markers:
                self.assertNotIn(marker, output)
            for marker in skip_markers:
                self.assertIn(marker, output)

    def test_powershell_gate_rejects_parse_and_self_test_failures(self):
        executable = self.require_powershell()
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "scripts/nested").mkdir(parents=True)
            (root / "ci/script-tests").mkdir(parents=True)
            driver = root / "ci/check-developer-tools.ps1"
            shutil.copyfile(ROOT / "ci/check-developer-tools.ps1", driver)
            source = root / "scripts/nested/tool.ps1"
            check = root / "ci/script-tests/tool.tests.ps1"
            for tool, test, marker in (
                ("function Broken {", "throw 'must not execute'", "Parse failed"),
                ("$value = 1", "throw 'self-test sentinel'", "self-test sentinel"),
                ("$value = 1", "exit 7", "Self-test failed"),
                ("$value = 1", "function Broken {", "Parse failed"),
            ):
                with self.subTest(marker=marker, test=test):
                    source.write_text(tool)
                    check.write_text(test)
                    result = subprocess.run(
                        [
                            executable,
                            "-NoProfile",
                            "-NonInteractive",
                            "-File",
                            str(driver),
                        ],
                        capture_output=True,
                        text=True,
                        check=False,
                    )
                    self.assertNotEqual(0, result.returncode)
                    self.assertIn(marker, result.stdout + result.stderr)
                    if tool == "function Broken {":
                        self.assertNotIn(
                            "must not execute", result.stdout + result.stderr
                        )

    def test_ci_screenshot_steps_only_run_for_eligible_events(self):
        job = workflow_jobs(self)["test-windows"]
        job_if = job["if"]
        names = SCREENSHOT_STEPS
        steps = [step for step in job["steps"] if step.get("name") in names]
        self.assertEqual(list(names), [step["name"] for step in steps])
        conditions = [step["if"] for step in steps]
        for step in steps:
            self.assertNotIn("continue-on-error", step)
            for token in ("always()", "failure()", "cancelled()"):
                self.assertNotIn(token, str(step))
        keys = (
            "github.event_name",
            "github.ref",
            "steps.changed-files.outputs.skip_gates",
            "steps.verified.outputs.run_id",
            "vars.WINDOWS_CI",
            "vars.NIGHTLY_CI",
        )
        cases = (
            ("pull_request", "refs/pull/1/merge", "false", "", "", "", False),
            ("push", "refs/heads/pr-crew/merge-train/1", "false", "", "", "", False),
            ("push", "refs/heads/main", "false", "", "", "", True),
            ("push", "refs/heads/main", "true", "", "", "", False),
            ("push", "refs/heads/main", "false", "12345", "", "", False),
            ("schedule", "refs/heads/main", "false", "", "", "", True),
            ("schedule", "refs/heads/main", "false", "", "", "on", True),
            ("schedule", "refs/heads/main", "false", "", "", "off", False),
            ("workflow_dispatch", "refs/heads/main", "false", "", "", "", True),
            ("workflow_dispatch", "refs/heads/main", "false", "", "", "off", True),
            ("push", "refs/heads/main", "false", "", "off", "", False),
            ("schedule", "refs/heads/main", "false", "", "off", "", False),
            ("workflow_dispatch", "refs/heads/main", "false", "", "off", "", False),
        )
        for *values, expected in cases:
            context = dict(zip(keys, values))
            with self.subTest(context=context):
                job_runs = _evaluate_expression(job_if, context)
                outcomes = {
                    name: job_runs and _evaluate_expression(condition, context)
                    for name, condition in zip(names, conditions)
                }
                self.assertEqual(dict.fromkeys(names, expected), outcomes)

    def test_screenshot_workflow_uses_bounded_fixture_wrapper(self):
        jobs = workflow_jobs(self)
        output = "artifacts/GitWizardUI-ci.png"
        steps_by_name = {step.get("name"): step for step in jobs["test-windows"]["steps"]}
        capture, upload = (steps_by_name[name] for name in SCREENSHOT_STEPS)
        steps = [step for job in jobs.values() for step in job.get("steps", [])]
        captures = [
            step
            for step in steps
            if "-File scripts/update-screenshots.ps1" in step.get("run", "")
        ]
        self.assertEqual([capture], captures)
        self.assertNotIn("-Configuration", capture["run"])
        wrapper = (ROOT / "scripts/update-screenshots.ps1").read_text(encoding="utf-8")
        self.assertIn("[string]$Configuration = 'Release'", wrapper)
        self.assertEqual(10, capture["timeout-minutes"])
        self.assertIn("-TimeoutSeconds 180", capture["run"])
        self.assertIn(f"-OutputPath {output}", capture["run"])
        uploads = [
            step
            for step in steps
            if step.get("with", {}).get("path") == output
            and "gitea-upload-artifact@" in step.get("uses", "")
        ]
        self.assertEqual([upload], uploads)
        self.assertEqual("error", upload["with"].get("if-no-files-found"))
        for step in steps:
            self.assertNotIn("dotnet run --project GitWizardUI.Screenshot", step.get("run", ""))

    def test_maintained_tools_are_linked_from_agent_instructions(self):
        instructions = (ROOT / "AGENTS.md").read_text()
        self.assertIn("## Maintained developer tools", instructions)
        self.assertIn("docs/maintained-developer-tools.md", instructions)
        self.assertIn("Only redundant code is deleted.", instructions)
        manual = (ROOT / "docs/manual-test-plan.md").read_text()
        self.assertIn("maintained-developer-tools.md", manual)

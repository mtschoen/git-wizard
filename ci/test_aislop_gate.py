"""Contracts for ci/aislop-gate.sh: pin preparation, stale-build refusal and the scan summary."""

import json
import os
import shutil
import subprocess
import unittest
from pathlib import Path

import fake_executables
from preflight_scratch import BASH, ROOT, ScratchDirectoryTestCase


def passing_report():
    return {
        "score": 100,
        "summary": {"files": 10},
        "engines": {"lint": {"executions": [
            {"tool": "jb inspectcode", "status": "ran"},
            {"tool": "roslynator", "status": "ran"},
        ]}},
    }


def write_scanner_cli(clone, report, exit_code=None):
    script = (
        'console.error("scanner args:", process.argv.slice(2).join(" "));\n'
        f"console.log(JSON.stringify({json.dumps(report)}));\n"
    )
    if exit_code is not None:
        script += f"process.exit({exit_code});\n"
    (clone / "dist/cli.js").write_text(script)




@unittest.skipUnless(BASH, "bash is required")
class AislopGateTests(ScratchDirectoryTestCase):
    def test_validate_pin_checks_the_fork_commit_without_exporting_state(self):
        script = self.directory / "tool/ci/aislop-gate.sh"
        script.parent.mkdir(parents=True)
        script.write_text(
            (ROOT / "ci/aislop-gate.sh").read_text(encoding="utf-8"),
            encoding="utf-8",
            newline="\n",
        )
        github_env = self.directory / "github-env"
        for commit, expected_exit in (("a" * 40, 0), ("not-a-commit", 1)):
            with self.subTest(commit=commit):
                (script.parent.parent / ".aislop").mkdir(exist_ok=True)
                (script.parent.parent / ".aislop/fork-commit").write_text(
                    commit, encoding="utf-8"
                )
                result = subprocess.run(
                    [BASH, str(script), "validate-pin"],
                    env={"PATH": os.environ["PATH"], "GITHUB_ENV": str(github_env)},
                    capture_output=True,
                    text=True,
                    check=False,
                )
                self.assertEqual(expected_exit, result.returncode, result.stderr)
                self.assertFalse(github_env.exists())

    def test_aislop_prepare_uses_external_state_and_fetches_pin(self):
        commit = (ROOT / ".aislop/fork-commit").read_text().strip()
        log = self.directory / "commands.log"
        fakes = fake_executables.install(
            self.directory / "executables",
            {
                # Like the real pnpm, report the packageManager version when run inside that package.
                "pnpm": '#!/usr/bin/env bash\n'
                'if [[ "$1" == --version ]]; then\n'
                '    if [[ -f package.json ]]; then echo 12.14.0; else echo "$PNPM_VERSION"; fi\n'
                '    exit 0\nfi\n'
                'printf "pnpm %s\\n" "$*" >> "$COMMAND_LOG"\nmkdir -p dist\ntouch dist/cli.js\n',
                "git": '#!/usr/bin/env bash\n[[ "$1" == -C && "$2" -ef "$EXPECTED_CLONE" ]] || exit 9\nprintf "%s\\n" "${*:3}" >> "$COMMAND_LOG"\n',
                "npx": '#!/usr/bin/env bash\nprintf "npx %s\\n" "$*" >> "$COMMAND_LOG"\nmkdir -p dist\ntouch dist/cli.js\n',
            },
            bash=BASH,
            ceiling=self.directory,
        )
        for state_variable in (
            "LOCALAPPDATA",
            "XDG_STATE_HOME",
            "HOME",
            "AISLOP_TOOL_DIRECTORY",
            "RUNNER_TEMP",
        ):
            with self.subTest(state_variable=state_variable):
                state = self.directory / state_variable
                base = state / ".local/state" if state_variable == "HOME" else state
                clone = base / "git-wizard/aislop"
                if state_variable == "AISLOP_TOOL_DIRECTORY":
                    clone = state
                elif state_variable == "RUNNER_TEMP":
                    clone = state / "aislop"
                (clone / ".git").mkdir(parents=True)
                (clone / "package.json").write_text(
                    '{"packageManager": "pnpm@12.14.0"}\n'
                )
                environment = dict(fakes)
                for variable in (
                    "AISLOP_TOOL_DIRECTORY",
                    "RUNNER_TEMP",
                    "LOCALAPPDATA",
                    "XDG_STATE_HOME",
                ):
                    environment.pop(variable, None)
                environment.update(
                    {
                        state_variable: state.as_posix(),
                        "COMMAND_LOG": str(log),
                        "EXPECTED_CLONE": clone.as_posix(),
                    }
                )
                install = "pnpm install --frozen-lockfile"
                npx_install = "npx -y pnpm@12.14.0 install --frozen-lockfile"
                environment["PNPM_VERSION"] = "12.14.0"
                if state_variable == "XDG_STATE_HOME":
                    environment["PNPM_VERSION"] = "9.15.0"
                    install = npx_install
                elif state_variable == "HOME":
                    environment = self.without_pnpm(environment)
                    install = npx_install
                result = subprocess.run(
                    [BASH, "ci/aislop-gate.sh", "prepare"],
                    cwd=ROOT,
                    env=environment,
                    capture_output=True,
                    text=True,
                    check=False,
                )
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
                self.assertEqual(
                    commit, (clone / ".git/build-receipt").read_text().strip()
                )
                commands = log.read_text().splitlines()
                self.assertEqual(
                    [
                        f"fetch origin {commit}",
                        f"checkout {commit}",
                        install,
                    ],
                    commands,
                )
                log.unlink()

    def without_pnpm(self, environment):
        """Return the environment with no pnpm on PATH, keeping the fake npx and git and the real node."""
        executables = self.directory / "without-pnpm"
        executables.mkdir(exist_ok=True)
        for name in ("git", "npx"):
            shutil.copy2(self.directory / "executables" / name, executables / name)
        node = executables / "node"
        node.write_text(f'#!/usr/bin/env bash\nexec "{Path(shutil.which("node")).as_posix()}" "$@"\n', newline="\n")
        node.chmod(0o755)
        remaining = [
            entry
            for entry in environment["PATH"].split(os.pathsep)
            if entry != str(self.directory / "executables") and not shutil.which("pnpm", path=entry)
        ]
        isolated = {**environment, "PATH": os.pathsep.join([str(executables), *remaining])}
        probe = subprocess.run([BASH, "-c", "command -v pnpm"], env=isolated, capture_output=True, check=False)
        self.assertNotEqual(0, probe.returncode, probe.stdout)
        return isolated

    def run_scanner(self, environment, *arguments):
        # File handles avoid heartbeat descendants keeping capture pipes open.
        output = self.directory / "scanner-output.log"
        with output.open("w") as stream:
            result = subprocess.run(
                [BASH, "ci/aislop-gate.sh", *arguments],
                cwd=ROOT,
                env=environment,
                stdout=stream,
                stderr=subprocess.STDOUT,
                check=False,
            )
        return result.returncode, output.read_text()

    def scanner_environment(self):
        commit = (ROOT / ".aislop/fork-commit").read_text().strip()
        clone = self.directory / "scanner"
        (clone / ".git").mkdir(parents=True)
        (clone / "dist").mkdir()
        (clone / "package.json").write_text('{"packageManager": "pnpm@12.14.0"}\n')
        write_scanner_cli(clone, passing_report())
        (clone / ".git/build-receipt").write_text(commit + "\n")
        environment = fake_executables.install(
            self.directory / "executables",
            {
                "git": f'#!/usr/bin/env bash\nif [[ "$3" == rev-parse ]]; then echo {commit}; fi\n',
                "npx": '#!/usr/bin/env bash\nexit "${PREPARE_EXIT:-0}"\n',
                "pnpm": '#!/usr/bin/env bash\nexit "${PREPARE_EXIT:-0}"\n',
                # End the optional heartbeat without waiting on a real clock.
                "sleep": "#!/usr/bin/env bash\nexit 1\n",
            },
            bash=BASH,
            ceiling=self.directory,
        )
        environment["AISLOP_TOOL_DIRECTORY"] = clone.as_posix()
        environment.pop("AISLOP_TIER", None)
        return clone, environment

    def test_invalid_tier_stops_before_scanner_launch(self):
        _, environment = self.scanner_environment()
        status, output = self.run_scanner({**environment, "AISLOP_TIER": "push"})
        self.assertEqual(2, status, output)
        self.assertNotIn("scanner args:", output)

    def test_gate_enforces_tier_at_the_scanner_boundary(self):
        clone, environment = self.scanner_environment()
        report = passing_report()
        report["skippedByRequest"] = ["lint.csharp.jb"]
        report["engines"]["lint"]["executions"][0]["status"] = "skipped-by-request"
        write_scanner_cli(clone, report)
        for tier, code, arguments in (
            ("full", 1, "ci . --json"),
            ("pull-request", 0, "ci . --json --skip-engine lint.csharp.jb"),
        ):
            with self.subTest(tier=tier):
                status, output = self.run_scanner({**environment, "AISLOP_TIER": tier})
                self.assertIn(f"scanner args: {arguments}\n", output)
                self.assertEqual(code, status, output)
                self.assertEqual(tier == "pull-request", "skipped by tier: lint.csharp.jb" in output)

    def test_failed_aislop_upgrade_refuses_stale_dist(self):
        clone, environment = self.scanner_environment()
        environment["PREPARE_EXIT"] = "7"
        for package_json, expected_exit in (
            ("{}\n", 1),
            ('{"packageManager": "npm@10.0.0"}\n', 1),
            ('{"packageManager": "pnpm@12.14"}\n', 1),
            ('{"packageManager": "pnpm@12.14.0"}\n', 7),
        ):
            with self.subTest(package_json=package_json):
                (clone / ".git/build-receipt").write_text("a" * 40 + "\n")
                (clone / "package.json").write_text(package_json)
                status, output = self.run_scanner(environment, "prepare")
                self.assertEqual(expected_exit, status, output)
                if expected_exit == 1:
                    self.assertIn("packageManager is missing or not pnpm@x.y.z", output)
                self.assertTrue((clone / "dist/cli.js").exists())
                status, output = self.run_scanner(environment)
                self.assertNotEqual(0, status, output)
                self.assertIn("Run: bash ci/aislop-gate.sh prepare", output)

    def test_aislop_reaps_heartbeat_child_before_exit(self):
        clone, environment = self.scanner_environment()
        process_file = self.directory / "heartbeat-process"
        environment["HEARTBEAT_PROCESS_FILE"] = process_file.as_posix()
        sleeper = self.directory / "executables/sleep"
        sleeper.write_text(
            "#!/usr/bin/env bash\n"
            'echo "$$" > "$HEARTBEAT_PROCESS_FILE"\n'
            "exec >/dev/null 2>&1\n"
            'exec node -e "setInterval(() => {}, 2147483647)"\n',
            newline="\n",
        )
        # The scanner finishes only after the heartbeat has started its child.
        scanner = clone / "dist/cli.js"
        scanner.write_text(
            'const fs = require("fs");\n'
            "function finish() {\n"
            "  if (!fs.existsSync(process.env.HEARTBEAT_PROCESS_FILE)) {\n"
            "    setImmediate(finish); return;\n"
            "  }\n"
            f"  console.log(JSON.stringify({json.dumps(passing_report())}));\n"
            "}\nfinish();\n"
        )
        status, output = self.run_scanner(environment)
        self.assertEqual(0, status, output)
        # A surviving child is killed here so a red regression run stays owned.
        result = subprocess.run(
            [
                BASH,
                "-c",
                'if kill -0 "$1" 2>/dev/null; then kill "$1"; exit 1; fi',
                "heartbeat-check",
                process_file.read_text().strip(),
            ],
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(0, result.returncode, "heartbeat child survived gate exit")

    def test_aislop_accepts_relative_results_directory(self):
        clone, environment = self.scanner_environment()
        environment["CI_RESULTS_DIRECTORY"] = (
            (self.directory / "results").relative_to(ROOT).as_posix()
        )
        for scanner_exit in (0, 1):
            with self.subTest(scanner_exit=scanner_exit):
                report = passing_report()
                report["diagnostics"] = [
                    {
                        "severity": "warning",
                        "rule": "example",
                        "filePath": "sample.cs",
                        "line": 1,
                        "message": "fixture diagnostic",
                    }
                ]
                write_scanner_cli(clone, report, scanner_exit)
                scanner = clone / "dist/cli.js"
                scanner.write_text(
                    'const assert = require("node:assert/strict");\n'
                    "for (const [name, value] of Object.entries({\n"
                    '  MSBUILDDISABLENODEREUSE: "1",\n'
                    '  DOTNET_CLI_USE_MSBUILD_SERVER: "0",\n'
                    '  MSBUILDUSESERVER: "0",\n'
                    '  UseSharedCompilation: "false"\n'
                    "})) assert.equal(process.env[name], value, name);\n"
                    + scanner.read_text()
                )
                status, output = self.run_scanner(environment)
                self.assertEqual(scanner_exit, status, output)
                self.assertIn("scanner args: ci . --json\n", output)
                self.assertNotIn("skipped by tier:", output)
                self.assertIn("aislop score 100 over 10 files", output)
                if scanner_exit:
                    self.assertIn("fixture diagnostic", output)
                self.assertNotIn("MODULE_NOT_FOUND", output)

    def test_aislop_prints_analyzer_execution_summary(self):
        clone, environment = self.scanner_environment()
        projects = [
            "GitWizard/GitWizard.csproj",
            "GitWizardTests/GitWizardTests.csproj",
            "GitWizardUI.Screenshot/GitWizardUI.Screenshot.csproj",
            "GitWizardUI/GitWizardUI.csproj",
            "git-wizard/git-wizard.csproj",
        ]
        report = passing_report()
        report["engines"] = {
            "lint": {
                "issues": 0,
                "skipped": False,
                "elapsed": 103033,
                "executions": [
                    {
                        "tool": tool,
                        "status": "ran",
                        "targets": [target],
                        "analyzedProjects": projects,
                        "excludedProjects": [],
                        "elapsed": elapsed,
                    }
                    for tool, target, elapsed in (
                        ("roslynator", "GitWizard/GitWizard.csproj", 64738),
                        ("jb inspectcode", "git-wizard.slnx", 102703),
                    )
                ],
            }
        }
        report["diagnostics"] = [
            {"engine": "lint", "severity": "warning", "rule": "x", "filePath": "a.cs"}
        ]
        for scanner_exit in (0, 1):
            with self.subTest(scanner_exit=scanner_exit):
                write_scanner_cli(clone, report, scanner_exit)
                status, output = self.run_scanner(environment)
                self.assertEqual(scanner_exit, status, output)
                self.assertIn("aislop analyzer roslynator: ran, 64.7s", output)
                self.assertIn("aislop analyzer jb inspectcode: ran, 102.7s", output)
                self.assertIn("5 analyzed projects", output)
                for project in projects:
                    self.assertIn(
                        f"aislop analyzer jb inspectcode analyzed: {project}", output
                    )
                    self.assertIn(
                        f"aislop analyzer roslynator analyzed: {project}", output
                    )
                self.assertIn(
                    "aislop findings by engine/severity: lint/warning=1", output
                )


if __name__ == "__main__":
    unittest.main()

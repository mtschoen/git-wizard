"""Contracts for ci/aislop-gate.sh: pin preparation, stale-build refusal and the scan summary."""

import json
import os
import shutil
import signal
import subprocess
import time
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


def _git(repo, *args):
    env = {
        **os.environ,
        "GIT_AUTHOR_NAME": "Test",
        "GIT_AUTHOR_EMAIL": "test@example.invalid",
        "GIT_COMMITTER_NAME": "Test",
        "GIT_COMMITTER_EMAIL": "test@example.invalid",
    }
    return subprocess.run(
        ["git", "-C", str(repo), *args],
        env=env,
        capture_output=True,
        text=True,
        check=True,
    ).stdout.strip()


def _wait_for_file(path, timeout=10.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if path.exists() and path.stat().st_size > 0:
            return
        time.sleep(0.02)
    raise AssertionError(f"timed out waiting for {path}")


def _write_exe(path, content):
    path.write_text(content, encoding="utf-8", newline="\n")
    path.chmod(0o755)


@unittest.skipUnless(BASH, "bash is required")
class StableFullTests(ScratchDirectoryTestCase):
    def _create_scanner_origin(self):
        origin = self.directory / "aislop-origin"
        origin.mkdir()
        _git(origin, "init", "-q")
        (origin / "package.json").write_text('{"packageManager": "pnpm@12.14.0"}\n', encoding="utf-8")
        _git(origin, "add", "package.json")
        _git(origin, "commit", "-q", "-m", "pin")
        return origin, _git(origin, "rev-parse", "HEAD")

    def _create_job_repo(self, name, pin, sub_origin=None):
        if sub_origin is None:
            sub_origin = self.directory / "mft-origin"
            sub_origin.mkdir()
            _git(sub_origin, "init", "-q")
            (sub_origin / "lib.txt").write_text("v1\n", encoding="utf-8")
            _git(sub_origin, "add", "lib.txt")
            _git(sub_origin, "commit", "-q", "-m", "sub")
        repo = self.directory / name
        repo.mkdir()
        _git(repo, "init", "-q")
        (repo / ".aislop").mkdir()
        (repo / ".aislop/fork-commit").write_text(f"{pin}\n", encoding="utf-8")
        (repo / ".aislop/config.yml").write_text("ci:\n  failBelow: 100\n", encoding="utf-8")
        (repo / "ci").mkdir()
        for rel in ("ci/aislop-gate.sh", "ci/aislop-report-summary.js"):
            (repo / rel).write_text((ROOT / rel).read_text(encoding="utf-8"), encoding="utf-8", newline="\n")
        (repo / "ci/gates.sh").write_text(
            '#!/usr/bin/env bash\nset -euo pipefail\n'
            'printf "gates:%s:%s\\n" "$1" "$(pwd -P)" >> "$TRACE_LOG"\n'
            'if [[ "$1" == native && -n "${HOLD_READY:-}" ]]; then\n'
            '  echo "$$" > "$HOLD_READY"\n'
            '  if [[ -n "${HOLD_FOREVER:-}" ]]; then exec node -e "setInterval(() => {}, 2147483647)"; fi\n'
            '  while [[ ! -f "$HOLD_RELEASE" ]]; do node -e "setTimeout(() => {}, 20)"; done\n'
            'fi\n'
            'if [[ "$1" == "${FAIL_GATE:-}" ]]; then exit 1; fi\n',
            encoding="utf-8",
            newline="\n",
        )
        (repo / "ci/windows-gates.ps1").write_text("# stub\n", encoding="utf-8")
        _git(repo, "-c", "protocol.file.allow=always", "submodule", "add", "-q", str(sub_origin), "external/MFTLib")
        _git(repo, "add", "-A")
        _git(repo, "commit", "-q", "-m", "init")
        head = _git(repo, "rev-parse", "HEAD")
        sub_head = _git(repo / "external/MFTLib", "rev-parse", "HEAD")
        _git(repo, "checkout", "-q", "--detach", head)
        _git(repo, "config", "http.https://example.invalid/.extraheader", "AUTHORIZATION: bearer secret")
        _write_exe(repo / ".git/hooks/post-checkout", "#!/usr/bin/env bash\nexit 0\n")
        return repo, sub_origin, head, sub_head

    def _make_env(self, origin, pilot, name, fake_uname=None):
        bin_dir = self.directory / f"bin-{name}"
        bin_dir.mkdir(exist_ok=True)
        scanner_js = (
            'const fs = require("node:fs");\n'
            'fs.appendFileSync(process.env.TRACE_LOG,\n'
            '  `scan:${fs.realpathSync.native(process.cwd())}|jb=${process.env.AISLOP_JB_CACHES_HOME ?? "<unset>"}|` +\n'
            '  `report=${process.env.REPORT}|tool=${process.env.AISLOP_TOOL_DIRECTORY}\\n`);\n'
            f'console.log(JSON.stringify({json.dumps(passing_report())}));\n'
        )
        _write_exe(
            bin_dir / "pnpm",
            '#!/usr/bin/env bash\n'
            'if [[ "$1" == --version ]]; then echo 12.14.0; exit 0; fi\n'
            'mkdir -p dist\n'
            f"cat <<'EOF' > dist/cli.js\n{scanner_js}EOF\n",
        )
        _write_exe(bin_dir / "pwsh", '#!/usr/bin/env bash\nprintf "pwsh:%s:%s\\n" "$*" "$(pwd -P)" >> "$TRACE_LOG"\n')
        _write_exe(bin_dir / "sleep", "#!/usr/bin/env bash\nexit 1\n")
        if fake_uname:
            _write_exe(bin_dir / "uname", f'#!/usr/bin/env bash\necho "{fake_uname}"\n')
        tool_dir = self.directory / f"tool-{name}"
        subprocess.run(["git", "clone", "-q", str(origin), str(tool_dir)], check=True)
        report = self.directory / f"report-{name}.json"
        trace = self.directory / f"trace-{name}.log"
        env = {
            **os.environ,
            "PATH": os.pathsep.join([str(bin_dir), os.environ["PATH"]]),
            "AISLOP_STABLE_ROOT": pilot.as_posix(),
            "AISLOP_TOOL_DIRECTORY": tool_dir.as_posix(),
            "REPORT": report.as_posix(),
            "TRACE_LOG": trace.as_posix(),
        }
        env.pop("AISLOP_JB_CACHES_HOME", None)
        return env, tool_dir, report, trace

    def test_stable_checkout_materializes_clean_tree_and_releases_lock(self):
        origin, pin = self._create_scanner_origin()
        repo, _, head, sub_head = self._create_job_repo("job1", pin)
        pilot = self.directory / "pilot"
        for stale in (pilot / "w/bin/old.dll", pilot / "w/obj/old.json", pilot / "w/.git/stale"):
            stale.parent.mkdir(parents=True, exist_ok=True)
            stale.write_text("stale", encoding="utf-8")
        (pilot / "jb").mkdir(parents=True, exist_ok=True)
        (pilot / "jb/kept").write_text("warm", encoding="utf-8")

        env, tool_dir, report, trace = self._make_env(origin, pilot, "win", fake_uname="MINGW64_NT-10.0")
        res = subprocess.run([BASH, "ci/aislop-gate.sh", "stable-full"], cwd=repo, env=env, capture_output=True, text=True, check=False)
        self.assertEqual(0, res.returncode, res.stdout + res.stderr)
        self.assertIn("stable-full: mode=stable reason=acquired-lease", res.stdout)
        self.assertFalse((pilot / "w.lock").exists())
        self.assertEqual("warm", (pilot / "jb/kept").read_text(encoding="utf-8"))
        self.assertEqual(head, _git(pilot / "w", "rev-parse", "HEAD"))
        self.assertEqual(sub_head, _git(pilot / "w/external/MFTLib", "rev-parse", "HEAD"))
        self.assertNotIn("extraheader", (pilot / "w/.git/config").read_text(encoding="utf-8"))
        self.assertFalse((pilot / "w/.git/hooks/post-checkout").exists())
        for stale in (pilot / "w/bin", pilot / "w/obj", pilot / "w/.git/stale"):
            self.assertFalse(stale.exists())
        real_w = str((pilot / "w").resolve())
        real_jb = str((pilot / "jb").resolve())
        lines = trace.read_text(encoding="utf-8").splitlines()
        self.assertIn(f"gates:native:{real_w}", lines)
        self.assertIn(f"pwsh:-NoProfile -File ci/windows-gates.ps1 native -Configuration Debug:{real_w}", lines)
        self.assertIn(f"gates:restore:{real_w}", lines)
        self.assertIn(f"scan:{real_w}|jb={real_jb}|report={report.as_posix()}|tool={tool_dir.as_posix()}", lines)

        trace.unlink()
        env["FAIL_GATE"] = "restore"
        fail = subprocess.run([BASH, "ci/aislop-gate.sh", "stable-full"], cwd=repo, env=env, capture_output=True, text=True, check=False)
        self.assertNotEqual(0, fail.returncode)
        self.assertFalse((pilot / "w.lock").exists())
        self.assertEqual(1, sum(1 for line in trace.read_text(encoding="utf-8").splitlines() if line.startswith("gates:restore:")))

    def test_contention_falls_back_immediately_without_mutating_stable_tree(self):
        origin, pin = self._create_scanner_origin()
        repo1, sub_origin, _, _ = self._create_job_repo("job-a", pin)
        repo2, _, _, _ = self._create_job_repo("job-b", pin, sub_origin=sub_origin)
        pilot = self.directory / "pilot"
        (pilot / "jb").mkdir(parents=True)
        (pilot / "jb/kept").write_text("v1", encoding="utf-8")
        env1, _, _, _ = self._make_env(origin, pilot, "a")
        ready, release = self.directory / "ready", self.directory / "release"
        env1.update({"HOLD_READY": ready.as_posix(), "HOLD_RELEASE": release.as_posix()})
        proc1 = subprocess.Popen([BASH, "ci/aislop-gate.sh", "stable-full"], cwd=repo1, env=env1, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        self.addCleanup(lambda: (release.write_text("go"), proc1.wait()) if proc1.poll() is None else None)
        _wait_for_file(ready)

        env2, tool2, report2, trace2 = self._make_env(origin, pilot, "b")
        env2["AISLOP_JB_CACHES_HOME"] = "/should/be/cleared"
        res2 = subprocess.run([BASH, "ci/aislop-gate.sh", "stable-full"], cwd=repo2, env=env2, capture_output=True, text=True, check=False)
        self.assertEqual(0, res2.returncode, res2.stdout + res2.stderr)
        self.assertIn("stable-full: mode=fallback reason=lock-busy", res2.stdout)
        self.assertTrue(report2.is_file())
        real_repo2 = str(repo2.resolve())
        self.assertIn(f"scan:{real_repo2}|jb=<unset>|report={report2.as_posix()}|tool={tool2.as_posix()}", trace2.read_text(encoding="utf-8"))
        self.assertEqual("v1", (pilot / "jb/kept").read_text(encoding="utf-8"))
        self.assertTrue((pilot / "w.lock").is_dir())

        release.write_text("go", encoding="utf-8")
        out1, err1 = proc1.communicate()
        self.assertEqual(0, proc1.returncode, out1 + err1)
        self.assertFalse((pilot / "w.lock").exists())

    def test_sigterm_preserves_lock_and_next_run_falls_back(self):
        origin, pin = self._create_scanner_origin()
        repo, _, _, _ = self._create_job_repo("job-term", pin)
        pilot = self.directory / "pilot"
        env1, _, _, _ = self._make_env(origin, pilot, "term1")
        pid_file = self.directory / "child.pid"
        env1.update({"HOLD_READY": pid_file.as_posix(), "HOLD_FOREVER": "1"})
        proc = subprocess.Popen([BASH, "ci/aislop-gate.sh", "stable-full"], cwd=repo, env=env1, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)

        def cleanup_child():
            if pid_file.exists():
                try:
                    os.kill(int(pid_file.read_text().strip()), signal.SIGKILL)
                except OSError:
                    pass
            if proc.poll() is None:
                proc.kill()
                proc.wait()

        self.addCleanup(cleanup_child)
        _wait_for_file(pid_file)
        proc.send_signal(signal.SIGTERM)
        proc.communicate()
        self.assertNotEqual(0, proc.returncode)
        self.assertTrue((pilot / "w.lock").is_dir())

        env2, _, _, trace2 = self._make_env(origin, pilot, "term2")
        res2 = subprocess.run([BASH, "ci/aislop-gate.sh", "stable-full"], cwd=repo, env=env2, capture_output=True, text=True, check=False)
        self.assertEqual(0, res2.returncode, res2.stdout + res2.stderr)
        self.assertIn("stable-full: mode=fallback reason=lock-busy", res2.stdout)
        self.assertIn("|jb=<unset>|", trace2.read_text(encoding="utf-8"))
        self.assertTrue((pilot / "w.lock").is_dir())

    def test_safety_refusals_for_symlinks_and_broken_submodules(self):
        origin, pin = self._create_scanner_origin()
        repo, _, _, _ = self._create_job_repo("job-safe", pin)
        target = self.directory / "external-target"
        target.mkdir()
        (target / "keep.txt").write_text("do-not-delete", encoding="utf-8")

        for kind in ("pilot-symlink", "work-symlink", "dangling-work"):
            with self.subTest(kind=kind):
                pilot = self.directory / f"pilot-{kind}"
                if kind == "pilot-symlink":
                    os.symlink(target, pilot)
                else:
                    pilot.mkdir()
                    os.symlink(target if kind == "work-symlink" else self.directory / "missing-target", pilot / "w")
                env, _, _, trace = self._make_env(origin, pilot, kind)
                res = subprocess.run([BASH, "ci/aislop-gate.sh", "stable-full"], cwd=repo, env=env, capture_output=True, text=True, check=False)
                self.assertEqual(0, res.returncode, res.stdout + res.stderr)
                self.assertIn("stable-full: mode=fallback reason=unsafe-pilot-root", res.stdout)
                self.assertIn("|jb=<unset>|", trace.read_text(encoding="utf-8"))
                self.assertEqual("do-not-delete", (target / "keep.txt").read_text(encoding="utf-8"))

        pilot_bad = self.directory / "pilot-bad-sub"
        # Mismatched submodule commit
        sub_dir = repo / "external/MFTLib"
        (sub_dir / "lib.txt").write_text("v2\n", encoding="utf-8")
        _git(sub_dir, "commit", "-q", "-am", "drift")
        env_m, _, _, trace_m = self._make_env(origin, pilot_bad, "mismatch")
        res_m = subprocess.run([BASH, "ci/aislop-gate.sh", "stable-full"], cwd=repo, env=env_m, capture_output=True, text=True, check=False)
        self.assertNotEqual(0, res_m.returncode)
        self.assertFalse((pilot_bad / "w.lock").exists())
        self.assertFalse(trace_m.exists())

        # Uninitialized submodule (missing .git)
        shutil.rmtree(sub_dir)
        sub_dir.mkdir()
        env_u, _, _, trace_u = self._make_env(origin, pilot_bad, "uninit")
        res_u = subprocess.run([BASH, "ci/aislop-gate.sh", "stable-full"], cwd=repo, env=env_u, capture_output=True, text=True, check=False)
        self.assertNotEqual(0, res_u.returncode)
        self.assertFalse((pilot_bad / "w.lock").exists())
        self.assertFalse(trace_u.exists())


if __name__ == "__main__":
    unittest.main()

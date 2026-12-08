"""Checkout decisions use git results, never guesses after a failed probe."""

import os
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import checkout


def completed(status=0, output=""):
    return subprocess.CompletedProcess([], status, output)


def pull_request_git(status, changed):
    """Git results for a pull request: shallow probe, fetch, merge base, diff."""
    return [completed(0, "true\n"), completed(), completed(0, "m" * 40 + "\n"), completed(status, changed)]


class CheckoutTests(unittest.TestCase):
    def test_cli_writes_lowercase_output_without_bom(self):
        with tempfile.TemporaryDirectory() as directory:
            output = Path(directory) / "output"
            with (
                patch("sys.argv", ["checkout.py", "pin-only"]),
                patch.dict(
                    os.environ,
                    {
                        "GITHUB_EVENT_NAME": "workflow_dispatch",
                        "GITHUB_OUTPUT": str(output),
                    },
                ),
            ):
                self.assertEqual(0, checkout.main())
            self.assertEqual(
                b"pin_only=false\nskip_gates=false\nrun_contracts=true\n", output.read_bytes().replace(b"\r\n", b"\n")
            )

    def test_workflows_reuse_shared_checkout_and_native_recipes(self):
        root = Path(__file__).resolve().parents[1]
        workflow = (root / ".gitea/workflows/ci.yml").read_text(encoding="utf-8")
        self.assertEqual(2, workflow.count("ci/checkout.py pin-only"))
        self.assertEqual(2, workflow.count("ci/checkout.py clean"))
        lines = workflow.splitlines()
        contract_guard = (
            "        if: github.event_name != 'pull_request' || "
            "(steps.changed-files.outputs.skip_gates != 'true' && "
            "steps.changed-files.outputs.run_contracts != 'false')"
        )
        self.assertEqual(
            [contract_guard, contract_guard],
            [
                lines[index + 1]
                for index, line in enumerate(lines)
                if line == "      - name: Preflight contract tests"
            ],
        )
        self.assertNotRegex(workflow, r"(?m)^[ \t]+git clean -ffxd[ \t]*$")
        for path in ("release.yml", "preview.yml", "screenshot.yml"):
            source = (root / ".gitea/workflows" / path).read_text(encoding="utf-8")
            self.assertIn("bash ci/gates.sh native", source)
            self.assertNotIn("dotnet build external", source)
            self.assertNotIn("cmake --build external", source)
        self.assertIn(
            "bash ci/gates.sh native",
            (root / ".preview/up").read_text(encoding="utf-8"),
        )
        screenshot = (root / ".gitea/workflows/screenshot.yml").read_text(
            encoding="utf-8"
        )
        self.assertNotIn("-c Debug", screenshot)
        release = (root / ".gitea/workflows/release.yml").read_text(encoding="utf-8")
        self.assertEqual(2, release.count("-getProperty:Version"))
        self.assertNotIn(
            "TEST-REPORT", (root / ".gitignore").read_text(encoding="utf-8")
        )
        report = root / "TEST-REPORT.md"
        if report.is_file():
            text = report.read_text(encoding="utf-8")
            self.assertTrue(
                text.startswith(
                    "# Test report: generated on main by CI; must not be edited in a pull request"
                )
            )
            self.assertRegex(text, r"(?m)^Source commit: [0-9a-f]{40}\r?$")
            self.assertRegex(text, r"(?m)^Workflow run: \d+\r?$")

    def test_pin_only_requires_a_successful_exact_single_file_diff(self):
        for changed, status, expected in (
            (".aislop/fork-commit\0", 0, True),
            ("TEST-REPORT.md\0", 0, True),
            (".aislop/fork-commit\0README.md\0", 0, False),
            ("TEST-REPORT.md\0README.md\0", 0, False),
            ("", 0, False),
            (".aislop/fork-commit\0", 1, False),
        ):
            with (
                self.subTest(changed=changed, status=status),
                patch.dict(
                    os.environ,
                    {"GITHUB_EVENT_NAME": "pull_request", "GITHUB_BASE_REF": "main"},
                ),
                patch.object(
                    checkout,
                    "git",
                    side_effect=pull_request_git(status, changed),
                ),
            ):
                self.assertEqual(expected, checkout.pin_only())

    def test_docs_only_is_a_pull_request_only_fixed_list(self):
        for event, paths, expected in (
            ("pull_request", ["README.md"], True),
            ("pull_request", ["README.md", "PLAN.md", "LICENSE.txt", "CLAUDE.md"], True),
            ("pull_request", ["Readme.MD"], True),
            ("pull_request", [".gitea/pull_request_template.md"], True),
            ("pull_request", [".agents/rules/antigravity-aislop-rules.md"], True),
            ("pull_request", ["skills-dev/sweeping-git-work/SKILL.md"], True),
            ("pull_request", ["README.md", "GitWizard/Repo.cs"], False),
            ("pull_request", ["AGENTS.md"], False),
            ("pull_request", ["docs/testing.md"], False),
            ("pull_request", ["docs/notes/prior-art-multi-repo-dashboards.md"], False),
            ("pull_request", ["TEST-REPORT.md"], False),
            ("pull_request", [".agents/hooks.json"], False),
            ("pull_request", ["skills-dev/tool.py"], False),
            ("pull_request", ["GitWizard/README.md"], False),
            ("pull_request", ["Screenshots/GitWizardUI.png"], False),
            ("pull_request", [], False),
            ("pull_request", None, False),
            ("push", ["README.md"], False),
            ("schedule", ["README.md"], False),
            ("workflow_dispatch", ["README.md"], False),
        ):
            with (
                self.subTest(event=event, paths=paths),
                patch.dict(os.environ, {"GITHUB_EVENT_NAME": event}),
            ):
                self.assertEqual(expected, checkout.docs_only(paths))

    def test_docs_only_list_never_overlaps_a_contract_input(self):
        listed = [
            *checkout.DOCS_ONLY_FILES,
            *checkout.DOCS_ONLY_EXACT,
            *(prefix + "page.md" for prefix in checkout.DOCS_ONLY_MARKDOWN_PREFIXES),
        ]
        for path in listed:
            with self.subTest(path=path):
                self.assertFalse(checkout.contracts_input(path))

    def test_contracts_scope_is_fail_open(self):
        for paths, expected in (
            (None, True),
            ([], True),
            (["README.md"], False),
            (["GitWizardUI/Views/MainWindow.axaml", "GitWizard/Repo.cs"], False),
            (["GitWizard/GitWizard.csproj"], True),
            (["GitWizard/Probe.CSPROJ"], True),
            (["GitWizard/Probe.cſproj"], True),
            (["GitWizard/packages.lock.json"], True),
            (["GitWizard/deep/Nested.csproj"], False),
            (["GitWizard/Probe.csproj/README.md"], True),
            (["GitWizard/Probe.CSPROJ/deep/file.txt"], True),
            (["GitWizard/Repo.cs", "ci/test_checkout.py"], True),
            (["scripts/verify-windows.sh"], True),
            (["tools/ci-preflight.sh"], True),
            ([".gitea/workflows/ci.yml"], True),
            (["AGENTS.md"], True),
            ([".gitattributes"], True),
            (["GitWizard/.gitattributes"], True),
            (["GitWizard/deep/.gitattributes"], True),
            (["docs/testing.md"], True),
            (["Directory.Build.props"], True),
            (["TEST-REPORT.md"], True),
            (["global.json"], True),
            (["GitWizard/global.json"], False),
            (["Scripts/new-tool.sh"], True),
            (["CI/test_new.py"], True),
            (["Tools/helper.sh"], True),
            ([".Gitea/Workflows/ci.yml"], True),
            ([".Preview/page.html"], True),
            ([".AISLOP/rules.yml"], True),
            (["Docs/testing.md"], True),
            (["agents.md"], True),
            (["Test-Report.md"], True),
            (["directory.build.PROPS"], True),
            (["Directory.Build.targets"], True),
            ([".editorconfig"], True),
            (["GitWizardTests/BannedSymbols.txt"], True),
            (["Git-Wizard.slnx"], True),
            (["Global.json"], True),
            (["GitWizard/Packages.Lock.Json"], True),
            (["GitWizard/.GitAttributes"], True),
        ):
            with self.subTest(paths=paths):
                self.assertEqual(expected, checkout.run_contracts(paths))

    def test_pin_only_keeps_exact_case_singleton_rule(self):
        self.assertFalse(checkout.only_early_exit(["test-report.md"]))
        self.assertFalse(checkout.only_early_exit([".aislop/Fork-Commit"]))

    def test_contracts_output_classifies_nul_delimited_git_paths(self):
        for status, changed, expected_pin_only, expected_skip, expected in (
            (0, "GitWizard/Repo.cs\0", "false", "false", "false"),
            (0, "ci/gates.sh\0", "false", "false", "true"),
            (0, "scripts/café.sh\0", "false", "false", "true"),
            (0, "scripts/helper.sh\0GitWizard/helper.sh\0", "false", "false", "true"),
            (0, "scripts/invalid-\udcff.sh\0", "false", "false", "true"),
            (0, "GitWizard/Probe.csproj/README.md\0", "false", "false", "true"),
            (0, "skills-dev/sample.csproj/README.md\0", "false", "false", "true"),
            (1, "GitWizard/Repo.cs\0", "false", "false", "true"),
            (0, ".aislop/fork-commit\0", "true", "true", "true"),
            (0, "TEST-REPORT.md\0", "true", "true", "true"),
            (0, "README.md\0", "false", "true", "false"),
            (0, "README.md\0GitWizard/Repo.cs\0", "false", "false", "false"),
            (0, "README.md\0docs/testing.md\0", "false", "false", "true"),
        ):
            with tempfile.TemporaryDirectory() as directory:
                output = Path(directory) / "output"
                with (
                    self.subTest(status=status, changed=changed),
                    patch("sys.argv", ["checkout.py", "pin-only"]),
                    patch.dict(
                        os.environ,
                        {
                            "GITHUB_EVENT_NAME": "pull_request",
                            "GITHUB_BASE_REF": "main",
                            "GITHUB_OUTPUT": str(output),
                        },
                    ),
                    patch.object(
                        checkout,
                        "git",
                        side_effect=pull_request_git(status, changed),
                    ) as git_mock,
                ):
                    self.assertEqual(0, checkout.main())
                    self.assertEqual(
                        (
                            f"pin_only={expected_pin_only}\nskip_gates={expected_skip}\n"
                            f"run_contracts={expected}\n"
                        ),
                        output.read_text(),
                    )
                    git_mock.assert_called_with(
                        "diff",
                        "--name-only",
                        "--no-renames",
                        "-z",
                        "m" * 40,
                        "HEAD",
                    )

    def test_pull_request_comparison_failures_run_everything(self):
        for results in (
            [completed(1)],
            [completed(0, "true\n"), completed(1)],
            [completed(0, "false\n"), completed(), completed(1)],
            [completed(0, "false\n"), completed(), completed(0, "\n")],
        ):
            with (
                self.subTest(results=len(results)),
                patch.dict(
                    os.environ,
                    {"GITHUB_EVENT_NAME": "pull_request", "GITHUB_BASE_REF": "main"},
                ),
                patch.object(checkout, "git", side_effect=results),
            ):
                paths = checkout.changed_paths()
                self.assertIsNone(paths)
                self.assertFalse(checkout.only_early_exit(paths))
                self.assertFalse(checkout.docs_only(paths))
                self.assertTrue(checkout.run_contracts(paths))

    def test_stale_base_still_classifies_from_the_pull_request_own_paths(self):
        """Real git: the base tip gained files after the branch was cut."""

        def run(directory, *arguments):
            subprocess.run(
                ["git", "-c", "user.name=t", "-c", "user.email=t@example.test", *arguments],
                cwd=directory, check=True, capture_output=True,
            )

        with tempfile.TemporaryDirectory() as scratch:
            origin = Path(scratch) / "origin.git"
            work = Path(scratch) / "work"
            run(scratch, "init", "--bare", "-b", "main", str(origin))
            run(scratch, "clone", str(origin), str(work))
            (work / ".aislop").mkdir()
            (work / ".aislop/fork-commit").write_text("one\n")
            run(work, "add", "-A")
            run(work, "commit", "-m", "base")
            run(work, "push", "origin", "main")
            run(work, "checkout", "-b", "bump")
            (work / ".aislop/fork-commit").write_text("two\n")
            run(work, "commit", "-am", "bump")
            run(work, "checkout", "main")
            (work / "ci").mkdir()
            (work / "ci/moved.py").write_text("moved\n")
            run(work, "add", "-A")
            run(work, "commit", "-m", "main moved on")
            run(work, "push", "origin", "main")
            shallow = Path(scratch) / "shallow"
            run(scratch, "clone", "--depth=1", "--branch", "main", origin.as_uri(), str(shallow))
            run(work, "push", "origin", "bump")
            run(shallow, "fetch", "--depth=1", "origin", "bump")
            run(shallow, "checkout", "FETCH_HEAD")
            previous = Path.cwd()
            os.chdir(shallow)
            try:
                with patch.dict(
                    os.environ,
                    {"GITHUB_EVENT_NAME": "pull_request", "GITHUB_BASE_REF": "main"},
                ):
                    self.assertEqual([".aislop/fork-commit"], checkout.changed_paths())
                    self.assertTrue(checkout.pin_only())
            finally:
                os.chdir(previous)

    def test_fetch_failure_never_skips_job(self):
        with (
            patch.dict(
                os.environ,
                {
                    "GITHUB_EVENT_NAME": "push",
                    "EVENT_BEFORE": "a" * 40,
                    "EVENT_AFTER": "b" * 40,
                },
            ),
            patch.object(
                checkout, "git", return_value=subprocess.CompletedProcess([], 1, "")
            ),
        ):
            self.assertFalse(checkout.pin_only())

    def test_push_diff_and_first_push(self):
        with patch.dict(
            os.environ,
            {
                "GITHUB_EVENT_NAME": "push",
                "EVENT_BEFORE": "a" * 40,
                "EVENT_AFTER": "b" * 40,
            },
        ):
            with patch.object(
                checkout,
                "git",
                side_effect=[
                    subprocess.CompletedProcess([], 0, ""),
                    subprocess.CompletedProcess([], 0, "TEST-REPORT.md\0"),
                ],
            ):
                self.assertTrue(checkout.pin_only())
            with patch.dict(os.environ, {"EVENT_BEFORE": "0" * 40}):
                self.assertFalse(checkout.pin_only())

    def test_push_never_takes_the_scanner_pin_shortcut(self):
        for event, changed, expected in (
            ("push", ".aislop/fork-commit\0", False),
            ("pull_request", ".aislop/fork-commit\0", True),
            ("push", "TEST-REPORT.md\0", True),
            ("pull_request", "TEST-REPORT.md\0", True),
        ):
            with tempfile.TemporaryDirectory() as directory:
                output = Path(directory) / "output"
                environment = {
                    "GITHUB_EVENT_NAME": event,
                    "GITHUB_OUTPUT": str(output),
                    "EVENT_BEFORE": "a" * 40,
                    "EVENT_AFTER": "b" * 40,
                    "GITHUB_BASE_REF": "main",
                }
                results = (
                    pull_request_git(0, changed)
                    if event == "pull_request"
                    else [completed(), completed(0, changed)]
                )
                with (
                    self.subTest(event=event, changed=changed),
                    patch("sys.argv", ["checkout.py", "pin-only"]),
                    patch.dict(os.environ, environment),
                    patch.object(checkout, "git", side_effect=results),
                ):
                    self.assertEqual(0, checkout.main())
                    flag = str(expected).lower()
                    self.assertEqual(
                        f"pin_only={flag}\nskip_gates={flag}\nrun_contracts=true\n",
                        output.read_text(),
                    )

    def test_clean_requires_successful_clean_and_empty_successful_status(self):
        for clean_status, status_status, output, expected in (
            (0, 0, "", 0),
            (1, 0, "", 1),
            (0, 1, "", 1),
            (0, 0, " M tracked\n", 1),
        ):
            with (
                self.subTest(clean=clean_status, status=status_status, output=output),
                patch.object(
                    checkout,
                    "git",
                    side_effect=[
                        subprocess.CompletedProcess([], clean_status, "", ""),
                        subprocess.CompletedProcess([], status_status, output, ""),
                    ],
                ),
            ):
                self.assertEqual(expected, checkout.clean_tree())

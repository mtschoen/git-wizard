"""Deterministic contracts for PATH-only POSIX bash resolution."""

import os
import unittest
from unittest.mock import patch

import bash_resolution


class BashResolutionTests(unittest.TestCase):
    def test_windows_skips_launcher_directories_before_git(self):
        for launcher in (
            "Windows/System32",
            "Windows/SysWOW64",
            "Windows/Sysnative",
            "Local/Microsoft/WindowsApps",
            "WINDOWS\\SYSTEM32\\nested",
        ):
            with self.subTest(launcher=launcher):
                checked = []

                def executable(candidate, checked=checked):
                    checked.append(candidate)
                    return True

                resolved = bash_resolution.resolve_bash(
                    search_path=os.pathsep.join((launcher, "Git/bin")),
                    is_windows=True,
                    is_executable=executable,
                )
                expected = os.path.abspath("Git/bin/bash.exe")
                self.assertEqual(expected, resolved)
                self.assertEqual([expected], checked)

    def test_current_directory_and_empty_entries_are_not_searched(self):
        checked = []
        current_bash = os.path.abspath("bash.exe")
        current_git = os.path.abspath("git.exe")

        def executable(candidate):
            checked.append(candidate)
            return candidate in (current_bash, current_git)

        with self.assertRaises(FileNotFoundError):
            bash_resolution.resolve_bash(
                search_path=os.pathsep + "elsewhere" + os.pathsep,
                is_windows=True,
                is_executable=executable,
            )
        self.assertEqual(
            [
                os.path.abspath("elsewhere/bash.exe"),
                os.path.abspath("elsewhere/git.exe"),
            ],
            checked,
        )

    def test_current_directory_git_cannot_override_git_on_path(self):
        current_git = os.path.abspath("git.exe")
        path_git = os.path.abspath("Git/cmd/git.exe")
        path_bash = os.path.abspath("Git/bin/bash.exe")
        parent_bash = os.path.join(
            os.path.dirname(os.getcwd()), "bin", "bash.exe"
        )
        executables = {current_git, path_git, path_bash, parent_bash}

        resolved = bash_resolution.resolve_bash(
            search_path="Git/cmd",
            is_windows=True,
            is_executable=lambda candidate: candidate in executables,
        )
        self.assertEqual(path_bash, resolved)

    def test_relative_entry_returns_absolute_path(self):
        resolved = bash_resolution.resolve_bash(
            search_path="relative-bin",
            is_windows=False,
            is_executable=lambda candidate: True,
        )
        self.assertTrue(os.path.isabs(resolved))
        self.assertEqual(os.path.join(os.getcwd(), "relative-bin", "bash"), resolved)

    def test_non_windows_uses_bash_and_keeps_path_order(self):
        checked = []

        def executable(candidate):
            checked.append(candidate)
            return candidate != os.path.abspath("missing/bash")

        resolved = bash_resolution.resolve_bash(
            search_path=os.pathsep.join(("missing", "System32", "later")),
            is_windows=False,
            is_executable=executable,
        )
        self.assertEqual(os.path.abspath("System32/bash"), resolved)
        self.assertEqual([os.path.abspath("missing/bash"), resolved], checked)

    def test_no_hit_names_all_entries_including_skipped_launchers(self):
        entries = ("missing", "Windows/System32", "also-missing")
        with self.assertRaises(FileNotFoundError) as raised:
            bash_resolution.resolve_bash(
                search_path=os.pathsep.join(entries),
                is_windows=True,
                is_executable=lambda candidate: False,
            )
        for entry in entries:
            self.assertIn(entry, str(raised.exception))

    def test_windows_without_bash_on_path_uses_the_git_install_of_git_on_path(self):
        git_root = os.path.abspath("Git")
        expected = os.path.join(git_root, "bin", "bash.exe")
        cases = {
            "cmd": ("Git/cmd", os.path.abspath("Git/cmd/git.exe")),
            "bin": ("Git/bin", os.path.abspath("Git/bin/git.exe")),
            "mingw64": (
                "Git/mingw64/bin",
                os.path.abspath("Git/mingw64/bin/git.exe"),
            ),
        }
        for name, (git_dir, git_executable) in cases.items():
            with self.subTest(layout=name):
                executables = {git_executable, expected}
                resolved = bash_resolution.resolve_bash(
                    search_path=os.pathsep.join(("Windows/System32", git_dir)),
                    is_windows=True,
                    is_executable=lambda candidate, executables=executables: (
                        candidate in executables
                    ),
                )
                self.assertEqual(expected, resolved)

    def test_windows_git_install_does_not_probe_parent_or_usr_bin(self):
        mingit_git = os.path.abspath("Tools/MinGit/cmd/git.exe")
        unrelated_parent_bash = os.path.abspath("Tools/bin/bash.exe")
        direct_shell = os.path.abspath("Tools/MinGit/usr/bin/bash.exe")
        executables = {mingit_git, unrelated_parent_bash, direct_shell}
        with self.assertRaises(FileNotFoundError) as raised:
            bash_resolution.resolve_bash(
                search_path="Tools/MinGit/cmd",
                is_windows=True,
                is_executable=lambda candidate: candidate in executables,
            )
        message = str(raised.exception)
        self.assertIn(os.path.abspath("Tools/MinGit/bin/bash.exe"), message)
        self.assertNotIn(unrelated_parent_bash, message)
        self.assertNotIn(direct_shell, message)

    def test_windows_unrecognized_git_layout_reports_layout(self):
        custom_git = os.path.abspath("Tools/Custom/git.exe")
        with self.assertRaisesRegex(
            FileNotFoundError, "not in a Git for Windows layout"
        ):
            bash_resolution.resolve_bash(
                search_path="Tools/Custom",
                is_windows=True,
                is_executable=lambda candidate: candidate == custom_git,
            )

    def test_bash_on_path_wins_over_the_git_install(self):
        checked = []

        def executable(candidate):
            checked.append(candidate)
            return True

        resolved = bash_resolution.resolve_bash(
            search_path="Other/bin" + os.pathsep + "Git/cmd",
            is_windows=True,
            is_executable=executable,
        )
        expected = os.path.abspath("Other/bin/bash.exe")
        self.assertEqual(expected, resolved)
        self.assertEqual([expected], checked)

    def test_non_windows_never_consults_git(self):
        checked = []

        def executable(candidate):
            checked.append(candidate)
            return False

        with self.assertRaises(FileNotFoundError):
            bash_resolution.resolve_bash(
                search_path="bin",
                is_windows=False,
                is_executable=executable,
            )
        self.assertEqual([os.path.abspath("bin/bash")], checked)

    def test_windows_failure_names_the_git_location_probed(self):
        git_executable = os.path.abspath("Git/cmd/git.exe")
        with self.assertRaises(FileNotFoundError) as raised:
            bash_resolution.resolve_bash(
                search_path="Git/cmd",
                is_windows=True,
                is_executable=lambda candidate: candidate == git_executable,
            )
        message = str(raised.exception)
        self.assertIn("Git/cmd", message)
        self.assertIn(os.path.join(os.path.abspath("Git"), "bin", "bash.exe"), message)

    def test_windows_failure_without_git_says_so(self):
        with self.assertRaisesRegex(FileNotFoundError, "git is not on PATH"):
            bash_resolution.resolve_bash(
                search_path="bin",
                is_windows=True,
                is_executable=lambda candidate: False,
            )

    def test_empty_path_raises_without_probing(self):
        for search_path in ("", os.pathsep):
            with (
                self.subTest(search_path=search_path),
                self.assertRaisesRegex(FileNotFoundError, "empty PATH"),
            ):
                bash_resolution.resolve_bash(
                    search_path=search_path,
                    is_windows=False,
                    is_executable=lambda candidate: self.fail("unexpected probe"),
                )

    def test_defaults_use_environment_and_interpreter_platform(self):
        for platform, name in (("win32", "bash.exe"), ("linux", "bash")):
            with self.subTest(platform=platform):
                with (
                    patch.dict(os.environ, {"PATH": "configured-bin"}),
                    patch.object(bash_resolution.sys, "platform", platform),
                ):
                    resolved = bash_resolution.resolve_bash(
                        is_executable=lambda candidate: True
                    )
                self.assertEqual(os.path.abspath(f"configured-bin/{name}"), resolved)

    def test_default_probe_requires_executable_file(self):
        for is_file, has_access in ((False, True), (True, False), (True, True)):
            with (
                self.subTest(is_file=is_file, has_access=has_access),
                patch.object(bash_resolution.os.path, "isfile", return_value=is_file),
                patch.object(bash_resolution.os, "access", return_value=has_access),
            ):
                if is_file and has_access:
                    self.assertEqual(
                        os.path.abspath("bin/bash"),
                        bash_resolution.resolve_bash(
                            search_path="bin", is_windows=False
                        ),
                    )
                else:
                    with self.assertRaises(FileNotFoundError):
                        bash_resolution.resolve_bash(
                            search_path="bin", is_windows=False
                        )

"""The fake-executable helper makes shell contracts fail closed instead of running real tools."""

import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

import fake_executables
from bash_resolution import resolve_bash

ROOT = Path(__file__).resolve().parents[1]
try:
    BASH = resolve_bash()
except FileNotFoundError:
    BASH = None
GIT = shutil.which("git")


@unittest.skipUnless(BASH, "bash is required")
class FakeExecutablesTests(unittest.TestCase):
    def setUp(self):
        scratch = ROOT / "artifacts"
        scratch.mkdir(exist_ok=True)
        self.directory = Path(
            self.enterContext(tempfile.TemporaryDirectory(dir=scratch))
        ).resolve()

    def test_scripts_are_lf_executable_and_resolved_first(self):
        executables = self.directory / "executables"
        environment = fake_executables.install(
            executables,
            {
                "git": "#!/usr/bin/env bash\necho fake-git\n",
                "npx": "#!/usr/bin/env bash\necho fake-npx\n",
            },
            bash=BASH,
            ceiling=self.directory,
        )

        result = subprocess.run(
            [BASH, "-c", "git; npx"],
            env=environment,
            capture_output=True,
            text=True,
            check=False,
        )

        self.assertNotIn(b"\r", (executables / "git").read_bytes())
        self.assertEqual(
            "fake-git\nfake-npx\n", result.stdout.replace("\r\n", "\n"), result.stderr
        )

    def test_a_name_resolved_elsewhere_fails_closed(self):
        executables = self.directory / "executables"
        executables.mkdir()
        environment = dict(os.environ)

        with self.assertRaisesRegex(AssertionError, "not the fake"):
            fake_executables.require_resolved(BASH, environment, executables, ("bash",))

    def test_a_different_directory_with_matching_suffix_fails_closed(self):
        expected = self.directory / "expected" / "case" / "executables"
        other = self.directory / "other" / "case" / "executables"
        for directory in (expected, other):
            directory.mkdir(parents=True)
            executable = directory / "npx"
            executable.write_text("#!/usr/bin/env bash\necho wrong\n", newline="\n")
            executable.chmod(0o755)
        environment = dict(os.environ)
        environment["PATH"] = f"{other}{os.pathsep}{expected}{os.pathsep}{environment['PATH']}"

        with self.assertRaisesRegex(AssertionError, "not the fake"):
            fake_executables.require_resolved(BASH, environment, expected, ("npx",))

    @unittest.skipUnless(GIT, "git is required")
    def test_real_git_cannot_climb_out_of_the_scratch_directory(self):
        base_environment = {
            key: value for key, value in os.environ.items() if not key.startswith("GIT_")
        }
        repository = self.directory / "outer"
        repository.mkdir()
        subprocess.run([GIT, "init", "-q", str(repository)], env=base_environment, check=True)
        clone = repository / "scratch" / "clone"
        (clone / ".git").mkdir(parents=True)
        environment = fake_executables.install(
            self.directory / "executables",
            {"unused": "#!/usr/bin/env bash\n"},
            bash=BASH,
            ceiling=repository,
            base=base_environment,
        )

        guarded = subprocess.run(
            [GIT, "-C", str(clone), "rev-parse", "--show-toplevel"],
            env=environment,
            capture_output=True,
            text=True,
            check=False,
        )
        unguarded = subprocess.run(
            [GIT, "-C", str(clone), "rev-parse", "--show-toplevel"],
            env=base_environment,
            capture_output=True,
            text=True,
            check=False,
        )

        # The control proves the hazard: without the ceiling git adopts the enclosing checkout.
        self.assertEqual(0, unguarded.returncode, unguarded.stderr)
        self.assertTrue(repository.samefile(unguarded.stdout.strip()))
        self.assertNotEqual(0, guarded.returncode, guarded.stdout)

    @unittest.skipUnless(GIT, "git is required")
    def test_real_git_cannot_use_transports_even_with_inherited_git_dir(self):
        base_environment = {
            key: value for key, value in os.environ.items() if not key.startswith("GIT_")
        }
        remote = self.directory / "remote.git"
        subprocess.run(
            [GIT, "init", "-q", "--bare", str(remote)], env=base_environment, check=True
        )
        repository = self.directory / "outer"
        repository.mkdir()
        subprocess.run([GIT, "init", "-q", str(repository)], env=base_environment, check=True)
        subprocess.run(
            [GIT, "-C", str(repository), "remote", "add", "origin", remote.as_uri()],
            env=base_environment,
            check=True,
        )
        clone = repository / "scratch" / "clone"
        (clone / ".git").mkdir(parents=True)
        inherited = dict(base_environment, GIT_DIR=str(repository / ".git"))
        environment = fake_executables.install(
            self.directory / "executables",
            {"unused": "#!/usr/bin/env bash\n"},
            bash=BASH,
            ceiling=repository,
            base=inherited,
        )

        self.assertEqual("", environment["GIT_ALLOW_PROTOCOL"])
        fetch = subprocess.run(
            [GIT, "-C", str(clone), "fetch", "origin"],
            env=environment,
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertNotEqual(0, fetch.returncode, fetch.stdout)
        self.assertIn("not allowed", fetch.stderr)


if __name__ == "__main__":
    unittest.main()

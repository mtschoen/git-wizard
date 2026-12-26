"""Scratch-directory fixture shared by the preflight and gate contract tests."""

import os
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import fake_executables
from bash_resolution import resolve_bash

ROOT = Path(__file__).resolve().parents[1]
try:
    BASH = resolve_bash()
except FileNotFoundError:
    BASH = None


class ScratchDirectoryTestCase(unittest.TestCase):
    """Gives each test a scratch directory and keeps preflight state inside it."""

    def setUp(self):
        scratch = ROOT / "artifacts"
        scratch.mkdir(exist_ok=True)
        directory = self.enterContext(tempfile.TemporaryDirectory(dir=scratch))
        self.directory = Path(directory).resolve()
        self.stamp = self.directory / "stamp.json"
        self.enterContext(
            patch.dict(
                os.environ,
                {
                    "CI_PREFLIGHT_STAMP_PATH": str(self.stamp),
                    "CI_RESULTS_DIRECTORY": str(self.directory / "results"),
                    "LOCALAPPDATA": str(self.directory / "state"),
                    "XDG_STATE_HOME": str(self.directory / "state"),
                },
            )
        )

    def run_gate_as(self, system, gate, commands, **extra_environment):
        """Run one ci/gates.sh gate on a host whose `uname` prints `system`.

        Each name in `commands` is a stub that only logs its arguments. Returns the finished
        process and the logged invocations, each as [name, *arguments].
        """
        log = self.directory / "commands.log"
        log.touch()
        logging_stub = '#!/usr/bin/env bash\nIFS=$\'\\t\'; printf "%s\\t%s\\n" "${0##*/}" "$*" >> "$COMMAND_LOG"\n'
        environment = fake_executables.install(
            self.directory / "executables",
            {"uname": f"#!/usr/bin/env bash\necho {system}\n"}
            | dict.fromkeys(commands, logging_stub),
            bash=BASH,
            ceiling=self.directory,
        )
        environment["COMMAND_LOG"] = str(log)
        environment.update(extra_environment)
        result = subprocess.run(
            [BASH, "ci/gates.sh", gate],
            cwd=ROOT,
            env=environment,
            capture_output=True,
            text=True,
            check=False,
        )
        return result, [line.split("\t") for line in log.read_text().splitlines()]

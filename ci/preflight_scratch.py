"""Scratch-directory fixture shared by the preflight contract tests."""

import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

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

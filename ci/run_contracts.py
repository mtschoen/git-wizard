"""Run the Python contract tests selected for the current platform.

--scope all runs every test (local preflight, nightly, manual dispatch, or unset scope).
--scope platform runs the tests classified for this platform plus test IDs with no
matching module or dotted prefix in CLASSIFICATION. Pull requests and pushes to
main or the merge train use this split across the Linux and Windows jobs (see
contract_platforms.py).
"""

import argparse
import os
import sys
import unittest
from pathlib import Path

import contract_platforms

DIRECTORY = Path(__file__).resolve().parent


def flatten(suite):
    for item in suite:
        if isinstance(item, unittest.TestSuite):
            yield from flatten(item)
        else:
            yield item


def current_platform():
    return contract_platforms.WINDOWS if os.name == "nt" else contract_platforms.LINUX


def select(tests, scope, platform):
    if scope == "all":
        return list(tests)
    return [test for test in tests if contract_platforms.runs_on(test.id(), platform)]


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--scope", choices=("all", "platform"), default="all")
    options = parser.parse_args(arguments)
    discovered = list(
        flatten(unittest.TestLoader().discover(str(DIRECTORY), "test_*.py"))
    )
    platform = current_platform()
    selected = select(discovered, options.scope, platform)
    print(
        f"Contract scope {options.scope} on {platform}: running {len(selected)} of {len(discovered)} tests"
    )
    result = unittest.TextTestRunner(verbosity=2).run(unittest.TestSuite(selected))
    return 0 if result.wasSuccessful() else 1


if __name__ == "__main__":
    sys.exit(main())

"""Contracts for the platform split of the contract suite: IDs with no matching prefix run on both platforms."""

import unittest
from pathlib import Path
from unittest.mock import patch

import contract_platforms
import run_contracts

ROOT = Path(__file__).resolve().parents[1]


def discovered_ids():
    suite = unittest.TestLoader().discover(str(run_contracts.DIRECTORY), "test_*.py")
    return [test.id() for test in run_contracts.flatten(suite)]


class ContractPlatformTests(unittest.TestCase):
    def test_unclassified_test_runs_on_both_platforms(self):
        with patch.dict(contract_platforms.CLASSIFICATION, clear=True):
            for platform in contract_platforms.PLATFORMS:
                self.assertTrue(contract_platforms.runs_on("test_new_module.NewTests.test_new", platform))

    def test_classified_test_runs_only_on_its_platform(self):
        table = {"test_a": (contract_platforms.LINUX, "reason"), "test_b": (contract_platforms.WINDOWS, "reason")}
        with patch.dict(contract_platforms.CLASSIFICATION, table, clear=True):
            self.assertTrue(contract_platforms.runs_on("test_a.Tests.test_x", contract_platforms.LINUX))
            self.assertFalse(contract_platforms.runs_on("test_a.Tests.test_x", contract_platforms.WINDOWS))
            self.assertTrue(contract_platforms.runs_on("test_b.Tests.test_x", contract_platforms.WINDOWS))
            self.assertFalse(contract_platforms.runs_on("test_b.Tests.test_x", contract_platforms.LINUX))

    def test_longest_entry_wins_and_a_prefix_never_matches_part_of_a_name(self):
        table = {
            "test_a": (contract_platforms.LINUX, "reason"),
            "test_a.Tests.test_x": (contract_platforms.WINDOWS, "reason"),
        }
        with patch.dict(contract_platforms.CLASSIFICATION, table, clear=True):
            self.assertEqual(contract_platforms.WINDOWS, contract_platforms.classification_of("test_a.Tests.test_x"))
            self.assertEqual(contract_platforms.LINUX, contract_platforms.classification_of("test_a.Tests.test_y"))
            self.assertIsNone(contract_platforms.classification_of("test_ab.Tests.test_x"))

    def test_every_entry_is_valid_and_names_an_existing_module_or_test(self):
        identifiers = discovered_ids()
        for key, (platform, reason) in contract_platforms.CLASSIFICATION.items():
            with self.subTest(entry=key):
                self.assertIn(platform, contract_platforms.PLATFORMS)
                self.assertTrue(reason.strip())
                self.assertTrue(
                    any(identifier == key or identifier.startswith(key + ".") for identifier in identifiers),
                    "stale classification entry",
                )
        self.assertTrue(
            contract_platforms.runs_on(
                "test_verify_windows.VerifyWindowsTests.test_remote_value_single_quote_delimiters_are_doubled",
                contract_platforms.WINDOWS,
            )
        )

    def test_every_test_runs_on_at_least_one_platform(self):
        identifiers = discovered_ids()
        self.assertIn("test_contract_platforms.ContractPlatformTests.test_unclassified_test_runs_on_both_platforms", identifiers)
        for identifier in identifiers:
            with self.subTest(test=identifier):
                self.assertTrue(any(contract_platforms.runs_on(identifier, platform) for platform in contract_platforms.PLATFORMS))

    def test_platform_scope_selects_unclassified_tests_and_all_scope_selects_everything(self):
        tests = list(run_contracts.flatten(unittest.TestLoader().discover(str(run_contracts.DIRECTORY), "test_*.py")))
        self.assertEqual(len(tests), len(run_contracts.select(tests, "all", contract_platforms.LINUX)))
        with patch.dict(contract_platforms.CLASSIFICATION, clear=True):
            for platform in contract_platforms.PLATFORMS:
                self.assertEqual(len(tests), len(run_contracts.select(tests, "platform", platform)))
        selected = {platform: {test.id() for test in run_contracts.select(tests, "platform", platform)} for platform in contract_platforms.PLATFORMS}
        self.assertEqual({test.id() for test in tests}, set.union(*selected.values()))

    def test_gate_and_both_contract_steps_wire_the_scope(self):
        gates = (ROOT / "ci/gates.sh").read_text(encoding="utf-8")
        self.assertIn('ci/run_contracts.py --scope "${CONTRACT_SCOPE:-all}"', gates)
        lines = (ROOT / ".gitea/workflows/ci.yml").read_text(encoding="utf-8").splitlines()
        scope = "          CONTRACT_SCOPE: ${{ (github.event_name == 'schedule' || github.event_name == 'workflow_dispatch') && 'all' || 'platform' }}"
        steps = [index for index, line in enumerate(lines) if line == "      - name: Preflight contract tests"]
        self.assertEqual(2, len(steps))
        for index in steps:
            self.assertIn(scope, lines[index : index + 8])


if __name__ == "__main__":
    unittest.main()

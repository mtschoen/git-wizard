import contextlib
import importlib.util
import io
import json
import tempfile
import unittest
import urllib.error
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parent.parent
SPECIFICATION = importlib.util.spec_from_file_location(
    "post_coverage_status", ROOT / "ci/post-coverage-status.py"
)
STATUS = importlib.util.module_from_spec(SPECIFICATION)
SPECIFICATION.loader.exec_module(STATUS)

REPORT = (
    '<coverage branch-rate="0.5"><packages><package><classes>'
    '<class filename="sample.cs"><lines>'
    '<line number="1" hits="1"/><line number="2" hits="0"/>'
    "</lines></class></classes></package></packages></coverage>"
)


class PostCoverageStatusTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)
        (self.directory / "coverage.cobertura.xml").write_text(REPORT)
        self.pattern = (self.directory / "**/coverage.cobertura.xml").as_posix()

    def run_main(self, *arguments):
        posts = []
        errors = io.StringIO()
        with (
            patch.object(STATUS, "_post", side_effect=lambda *call: posts.append(call)),
            contextlib.redirect_stderr(errors),
            contextlib.redirect_stdout(io.StringIO()),
        ):
            code = STATUS.main(["post-coverage-status.py", *arguments])
        return code, posts, errors.getvalue()

    def test_default_context_is_the_pr_crew_merge_gate_context(self):
        code, posts, _ = self.run_main("--cobertura", self.pattern)
        self.assertEqual(0, code)
        self.assertEqual(
            [("pr-crew/coverage", "success", "50.0% line coverage")], posts
        )

    def test_context_option_names_the_posted_status(self):
        code, posts, _ = self.run_main(
            "--cobertura", self.pattern, "--context", "pr-crew/coverage-windows"
        )
        self.assertEqual(0, code)
        self.assertEqual("pr-crew/coverage-windows", posts[0][0])

    def test_unreadable_report_posts_error_and_fails_the_gate_naming_the_glob(self):
        missing = (self.directory / "absent/**/coverage.cobertura.xml").as_posix()
        code, posts, errors = self.run_main(
            "--cobertura",
            missing,
            "--gate-measurement",
            "windows",
            "--context",
            "pr-crew/coverage-windows",
        )
        self.assertEqual(1, code)
        self.assertEqual(
            [("pr-crew/coverage-windows", "error", "coverage measurement failed")],
            posts,
        )
        self.assertIn(missing, errors)

    def test_unreadable_report_without_a_gate_stays_nonfatal(self):
        code, posts, _ = self.run_main(
            "--cobertura", self.directory.as_posix() + "/none.xml"
        )
        self.assertEqual(0, code)
        self.assertEqual("error", posts[0][1])

    def test_gate_fails_below_the_tracked_threshold_and_passes_at_it(self):
        for threshold, expected in ((50.01, 1), (50, 0), (49.99, 0)):
            with self.subTest(threshold=threshold):
                with patch.object(
                    STATUS, "_tracked_line_threshold", return_value=threshold
                ):
                    code, _, _ = self.run_main(
                        "--cobertura",
                        self.pattern,
                        "--gate-measurement",
                        "linux",
                        "--skip-post",
                    )
                self.assertEqual(expected, code)

    def test_each_measurement_has_its_own_tracked_threshold(self):
        tracked = json.loads((ROOT / "ci/coverage-thresholds.json").read_text())
        self.assertEqual({"linux", "windows"}, set(tracked))
        for measurement, entry in tracked.items():
            self.assertEqual(
                float(entry["line"]), STATUS._tracked_line_threshold(measurement)
            )

    def test_a_measurement_without_a_tracked_threshold_fails_naming_it(self):
        with self.assertRaisesRegex(SystemExit, "tracks no coverage threshold for macos"):
            self.run_main("--cobertura", self.pattern, "--skip-post", "--gate-measurement", "macos")

    def test_advisory_never_fails_and_says_why_a_measurement_is_unavailable(self):
        code, posts, _ = self.run_main("--cobertura", self.pattern, "--advisory")
        self.assertEqual(
            (0, [("pr-crew/coverage", "success", "50.0% line coverage")]), (code, posts)
        )
        missing = (self.directory / "absent/**/coverage.cobertura.xml").as_posix()
        code, posts, _ = self.run_main("--cobertura", missing, "--advisory")
        self.assertEqual(0, code)
        self.assertEqual("success", posts[0][1])
        self.assertTrue(
            posts[0][2].startswith("coverage unavailable: no Cobertura XML")
        )

    def test_runner_os_is_named_in_the_status_and_the_summary(self):
        summary = self.directory / "summary.md"
        missing = (self.directory / "absent/**/coverage.cobertura.xml").as_posix()
        with patch.dict("os.environ", {"GITHUB_STEP_SUMMARY": str(summary)}):
            for pattern, expected in (
                (self.pattern, "50.0% line coverage (Windows)"),
                (missing, "coverage unavailable (Windows): no Cobertura XML"),
            ):
                code, posts, _ = self.run_main(
                    "--cobertura", pattern, "--advisory", "--summary", "--runner-os", "Windows"
                )
                self.assertEqual(0, code)
                self.assertTrue(posts[0][2].startswith(expected), posts)
        self.assertIn("## Coverage (Windows)\n", summary.read_text())

    def test_advisory_cannot_be_combined_with_a_gate(self):
        with self.assertRaises(SystemExit), contextlib.redirect_stderr(io.StringIO()):
            self.run_main(
                "--cobertura", self.pattern, "--advisory", "--gate-measurement", "linux"
            )

    def test_sources_under_external_do_not_count_toward_the_percent(self):
        vendored = (
            "<coverage><packages><package><classes>"
            '<class filename="C:/work/external/MFTLib/Vendored.cs"><lines>'
            '<line number="1" hits="0"/><line number="2" hits="0"/>'
            '<line number="3" hits="0"/><line number="4" hits="0"/>'
            "</lines></class></classes></package></packages></coverage>"
        )
        other = self.directory / "vendored"
        other.mkdir()
        (other / "coverage.cobertura.xml").write_text(vendored)

        code, posts, _ = self.run_main("--cobertura", self.pattern)

        self.assertEqual(0, code)
        self.assertEqual(
            [("pr-crew/coverage", "success", "50.0% line coverage")], posts
        )

    def test_advisory_survives_status_post_http_errors_with_diagnostic(self):
        error = urllib.error.HTTPError(
            "https://example.invalid/statuses", 503, "Service Unavailable", {}, None
        )
        missing = (self.directory / "absent/**/coverage.cobertura.xml").as_posix()
        for target in (self.pattern, missing):
            with self.subTest(target=target):
                stderr = io.StringIO()
                with (
                    patch.object(STATUS, "_post", side_effect=error),
                    contextlib.redirect_stderr(stderr),
                    contextlib.redirect_stdout(io.StringIO()),
                ):
                    code = STATUS.main(
                        ["post-coverage-status.py", "--cobertura", target, "--advisory"]
                    )
                self.assertEqual(0, code)
                self.assertIn("503", stderr.getvalue())
        with (
            patch.object(STATUS, "_post", side_effect=error),
            self.assertRaises(urllib.error.HTTPError),
        ):
            STATUS.main(["post-coverage-status.py", "--cobertura", self.pattern])

    def test_tracked_thresholds_have_valid_shape_and_range(self):
        tracked = json.loads((ROOT / "ci/coverage-thresholds.json").read_text())
        self.assertEqual({"linux", "windows"}, set(tracked))
        for entry in tracked.values():
            self.assertEqual({"line"}, set(entry))
            value = entry["line"]
            self.assertIsInstance(value, (int, float))
            self.assertNotIsInstance(value, bool)
            self.assertGreater(value, 0)
            self.assertLessEqual(value, 100)

    def test_the_gates_recipe_gates_by_platform_measurement_and_advisories_otherwise(
        self,
    ):
        recipe = (ROOT / "ci/gates.sh").read_text()
        self.assertIn('gate=(--gate-measurement "$platform")', recipe)
        self.assertIn("gate=(--advisory)", recipe)


if __name__ == "__main__":
    unittest.main()

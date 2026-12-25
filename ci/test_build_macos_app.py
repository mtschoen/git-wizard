"""scripts/build_macos_app.py behind patched command seams, so it runs without a Mac."""

import contextlib
import importlib.util
import io
import plistlib
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from test_init import completed, tools

SCRIPT = Path(__file__).resolve().parents[1] / "scripts/build_macos_app.py"
SPEC = importlib.util.spec_from_file_location("build_macos_app", SCRIPT)
build_macos_app = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(build_macos_app)

COMMITTED_LOCK = "GitWizardUI/packages.lock.json"

PROPERTIES = (
    '{"Properties": {"Version": "2.3.4", "NETCoreSdkRuntimeIdentifier": "osx-arm64"}}'
)


class FakeBuild:
    """Stands in for dotnet, sips, iconutil and codesign, writing the files they would."""

    def __init__(self, failing=None):
        self.failing = failing
        self.commands = []

    def __call__(self, command, root, capture=False):
        self.commands.append(command)
        if self.failing and self.failing in command:
            return completed(1, output="child failed")
        if command[:2] == ["dotnet", "msbuild"]:
            return completed(output=PROPERTIES)
        if command[:2] == ["dotnet", "publish"]:
            output = Path(command[command.index("-o") + 1])
            (output / build_macos_app.EXECUTABLE).write_text("new")
            self.restore(command, root)
        if command[0] in ("sips", "iconutil"):
            Path(command[-1]).write_text("image")
        return completed()

    @staticmethod
    def restore(command, root):
        """A runtime identifier restore writes the lock file NuGet is pointed at."""
        prefix = "-p:NuGetLockFilePath="
        lock = next(
            (c.removeprefix(prefix) for c in command if c.startswith(prefix)),
            "packages.lock.json",
        )
        path = root / Path(COMMITTED_LOCK).parent / lock
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text("restored")


class BundleTestCase(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        for relative in (
            build_macos_app.SUBMODULE_PROJECT,
            build_macos_app.MFTLIB_ASSEMBLY,
        ):
            path = self.root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.touch()
        lock = self.root / COMMITTED_LOCK
        lock.parent.mkdir(parents=True, exist_ok=True)
        lock.write_text("committed")
        self.output = self.root / build_macos_app.OUTPUT_DIRECTORY
        self.bundle = self.output / build_macos_app.BUNDLE_NAME

    def run_main(self, fake, platform="darwin", present=("dotnet",)):
        errors = io.StringIO()
        with (
            patch.object(build_macos_app, "run_command", fake),
            contextlib.redirect_stdout(io.StringIO()),
            contextlib.redirect_stderr(errors),
        ):
            code = build_macos_app.main(self.root, platform, tools(*present))
        return code, errors.getvalue()

    def make_previous_bundle(self):
        self.bundle.mkdir(parents=True)
        (self.bundle / "previous").write_text("old")


class LayoutTests(BundleTestCase):
    def test_bundle_has_the_layout_and_information_properties(self):
        code, errors = self.run_main(FakeBuild())
        self.assertEqual((0, ""), (code, errors))
        contents = self.bundle / "Contents"
        self.assertTrue((contents / "MacOS" / "GitWizardUI").is_file())
        self.assertTrue((contents / "Resources" / "appicon.icns").is_file())
        with (contents / "Info.plist").open("rb") as stream:
            properties = plistlib.load(stream)
        self.assertEqual(
            {
                "CFBundleName": "GitWizard",
                "CFBundleDisplayName": "GitWizard",
                "CFBundleIdentifier": "io.github.mtschoen.gitwizard",
                "CFBundleExecutable": "GitWizardUI",
                "CFBundleIconFile": "appicon.icns",
                "CFBundlePackageType": "APPL",
                "CFBundleInfoDictionaryVersion": "6.0",
                "CFBundleShortVersionString": "2.3.4",
                "CFBundleVersion": "2.3.4",
                "LSMinimumSystemVersion": "15.0",
                "NSHighResolutionCapable": True,
            },
            properties,
        )
        self.assertEqual([self.bundle], list(self.output.iterdir()))

    def test_publishing_keeps_the_committed_lock_file(self):
        code, _ = self.run_main(FakeBuild())
        self.assertEqual(0, code)
        self.assertEqual("committed", (self.root / COMMITTED_LOCK).read_text())

    def test_publishes_self_contained_then_signs_and_verifies(self):
        fake = FakeBuild()
        self.run_main(fake)
        publish = next(c for c in fake.commands if c[:2] == ["dotnet", "publish"])
        self.assertIn("--self-contained", publish)
        self.assertEqual("osx-arm64", publish[publish.index("-r") + 1])
        signing = [c[1:-1] for c in fake.commands if c[0] == "codesign"]
        self.assertEqual(
            [["--force", "--deep", "-s", "-"], ["--verify", "--deep", "--strict"]],
            signing,
        )

    def test_icon_is_rendered_at_every_size_iconutil_expects(self):
        fake = FakeBuild()
        self.run_main(fake)
        rendered = {Path(c[-1]).name: c[2] for c in fake.commands if c[0] == "sips"}
        self.assertEqual(10, len(rendered))
        self.assertEqual("16", rendered["icon_16x16.png"])
        self.assertEqual("1024", rendered["icon_512x512@2x.png"])

    def test_a_previous_bundle_is_replaced_and_neighbors_are_kept(self):
        self.make_previous_bundle()
        (self.output / "keep").write_text("mine")
        code, _ = self.run_main(FakeBuild())
        self.assertEqual(0, code)
        self.assertFalse((self.bundle / "previous").exists())
        self.assertEqual("mine", (self.output / "keep").read_text())


class FailureTests(BundleTestCase):
    def assert_one_line_failure(self, expected, **options):
        fake = FakeBuild()
        code, errors = self.run_main(fake, **options)
        self.assertEqual(1, code)
        self.assertEqual(1, len(errors.strip().splitlines()), errors)
        self.assertIn(expected, errors)
        self.assertEqual([], fake.commands)
        self.assertFalse(self.bundle.exists())

    def test_refuses_to_run_off_macos(self):
        for platform in ("linux", "win32"):
            self.assert_one_line_failure("only be built on macOS", platform=platform)

    def test_missing_dotnet(self):
        self.assert_one_line_failure("dotnet SDK", present=())

    def test_missing_mftlib_build(self):
        (self.root / build_macos_app.MFTLIB_ASSEMBLY).unlink()
        self.assert_one_line_failure("MFTLib is not built")

    def test_missing_submodule(self):
        (self.root / build_macos_app.SUBMODULE_PROJECT).unlink()
        self.assert_one_line_failure("Missing MFTLib submodule")

    def test_any_child_failure_leaves_no_new_bundle(self):
        for failing in ("msbuild", "publish", "sips", "iconutil", "--force", "--verify"):
            with self.subTest(failing=failing):
                code, errors = self.run_main(FakeBuild(failing))
                self.assertEqual(1, code)
                self.assertIn("child failed", errors)
                self.assertEqual([], list(self.output.iterdir()))

    def test_a_failed_run_keeps_the_previous_bundle(self):
        self.make_previous_bundle()
        code, _ = self.run_main(FakeBuild("--verify"))
        self.assertEqual(1, code)
        self.assertEqual("old", (self.bundle / "previous").read_text())
        self.assertEqual([self.bundle], list(self.output.iterdir()))

    def test_a_file_at_the_output_path_is_not_replaced(self):
        self.output.mkdir(parents=True)
        self.bundle.write_text("not a bundle")
        code, errors = self.run_main(FakeBuild())
        self.assertEqual(1, code)
        self.assertIn("Not replacing", errors)
        self.assertEqual("not a bundle", self.bundle.read_text())


if __name__ == "__main__":
    unittest.main()

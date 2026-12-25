"""Build `GitWizard.app` on a Mac: `python3 scripts/build_macos_app.py`.

Publishes GitWizardUI self-contained for this Mac's runtime identifier (an app opened from Finder
does not see DOTNET_ROOT), turns `appicon.png` into the bundle icon, writes `Info.plist`, then
signs the bundle ad hoc and verifies it. The bundle is assembled in a staging folder and moved into
`artifacts/macos/` only after every step succeeded, so a failed run leaves no new bundle there.
"""

import json
import plistlib
import shutil
import sys
import tempfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "ci"))

from init import ROOT, InitFailure, run_command

APP_NAME = "GitWizard"
BUNDLE_NAME = f"{APP_NAME}.app"
BUNDLE_IDENTIFIER = "io.github.mtschoen.gitwizard"
EXECUTABLE = "GitWizardUI"
ICON_FILE = "appicon.icns"
# The oldest macOS in .NET 10's supported operating system list.
MINIMUM_SYSTEM_VERSION = "15.0"
PROJECT = "GitWizardUI/GitWizardUI.csproj"
ICON_SOURCE = "GitWizardUI/Assets/appicon.png"
OUTPUT_DIRECTORY = "artifacts/macos"
# Relative to each published project: a runtime identifier restore rewrites the lock file it is
# pointed at, and the committed packages.lock.json files are portable.
LOCK_FILE = "obj/packages.macos.lock.json"
SUBMODULE_PROJECT = "external/MFTLib/MFTLib/MFTLib.csproj"
MFTLIB_ASSEMBLY = "external/MFTLib/MFTLib/bin/x64/Release/net10.0/MFTLib.dll"
# The point sizes iconutil expects, each also supplied at twice the pixels.
ICON_SIZES = (16, 32, 128, 256, 512)


def require_output(command, root, failure_message):
    """Run a child, showing what it printed only when it failed; return its standard output."""
    result = run_command(command, root, capture=True)
    if result.returncode != 0:
        sys.stderr.write(result.stdout + result.stderr)
        raise InitFailure(failure_message)
    return result.stdout


def check_prerequisites(root, platform, find_executable):
    if platform != "darwin":
        raise InitFailure("The macOS app bundle can only be built on macOS.")
    if not find_executable("dotnet"):
        raise InitFailure("Missing prerequisite: dotnet SDK (10.x) is not on PATH.")
    if not (root / SUBMODULE_PROJECT).is_file():
        raise InitFailure(
            "Missing MFTLib submodule: run git submodule update --init --recursive"
        )
    if not (root / MFTLIB_ASSEMBLY).is_file():
        raise InitFailure(
            f"MFTLib is not built: run dotnet build {SUBMODULE_PROJECT} -c Release -p:Platform=x64"
        )


def read_project_properties(root):
    """Return (version, host runtime identifier) as MSBuild evaluates them for the app."""
    output = require_output(
        [
            "dotnet",
            "msbuild",
            PROJECT,
            "-getProperty:Version,NETCoreSdkRuntimeIdentifier",
        ],
        root,
        "Could not read the app's version and runtime identifier.",
    )
    properties = json.loads(output)["Properties"]
    return properties["Version"], properties["NETCoreSdkRuntimeIdentifier"]


def publish(root, runtime_identifier, destination):
    print(f"Publishing {APP_NAME} ({runtime_identifier}, self-contained)...")
    require_output(
        [
            "dotnet",
            "publish",
            PROJECT,
            "-c",
            "Release",
            "-r",
            runtime_identifier,
            "--self-contained",
            f"-p:NuGetLockFilePath={LOCK_FILE}",
            "-o",
            str(destination),
        ],
        root,
        "dotnet publish failed.",
    )
    if not (destination / EXECUTABLE).is_file():
        raise InitFailure(f"dotnet publish produced no {EXECUTABLE} executable.")


def create_icon(root, staging, destination):
    print("Creating the icon...")
    iconset = staging / "appicon.iconset"
    iconset.mkdir()
    for size in ICON_SIZES:
        for scale, suffix in ((1, ""), (2, "@2x")):
            pixels = str(size * scale)
            image = iconset / f"icon_{size}x{size}{suffix}.png"
            require_output(
                ["sips", "-z", pixels, pixels, ICON_SOURCE, "--out", str(image)],
                root,
                "Could not resize the icon with sips.",
            )
    require_output(
        ["iconutil", "-c", "icns", str(iconset), "-o", str(destination)],
        root,
        "Could not create the icon with iconutil.",
    )


def information_properties(version):
    return {
        "CFBundleName": APP_NAME,
        "CFBundleDisplayName": APP_NAME,
        "CFBundleIdentifier": BUNDLE_IDENTIFIER,
        "CFBundleExecutable": EXECUTABLE,
        "CFBundleIconFile": ICON_FILE,
        "CFBundlePackageType": "APPL",
        "CFBundleInfoDictionaryVersion": "6.0",
        "CFBundleShortVersionString": version,
        "CFBundleVersion": version,
        "LSMinimumSystemVersion": MINIMUM_SYSTEM_VERSION,
        "NSHighResolutionCapable": True,
    }


def assemble(root, staging):
    """Build, sign and verify the bundle inside `staging`; return its path."""
    version, runtime_identifier = read_project_properties(root)
    bundle = staging / BUNDLE_NAME
    executables = bundle / "Contents" / "MacOS"
    resources = bundle / "Contents" / "Resources"
    executables.mkdir(parents=True)
    resources.mkdir()
    publish(root, runtime_identifier, executables)
    create_icon(root, staging, resources / ICON_FILE)
    with (bundle / "Contents" / "Info.plist").open("wb") as stream:
        plistlib.dump(information_properties(version), stream)
    print("Signing (ad hoc) and verifying...")
    require_output(
        ["codesign", "--force", "--deep", "-s", "-", str(bundle)],
        root,
        "codesign failed.",
    )
    require_output(
        ["codesign", "--verify", "--deep", "--strict", str(bundle)],
        root,
        "The signed bundle did not verify.",
    )
    return bundle


def build_bundle(root):
    output = root / OUTPUT_DIRECTORY
    output.mkdir(parents=True, exist_ok=True)
    destination = output / BUNDLE_NAME
    if destination.is_symlink() or (destination.exists() and not destination.is_dir()):
        raise InitFailure(
            f"Not replacing {destination}: it is not an app bundle folder."
        )
    with tempfile.TemporaryDirectory(prefix=".staging-", dir=output) as directory:
        staging = Path(directory)
        bundle = assemble(root, staging)
        if destination.exists():
            # Moved into staging, so the old bundle is deleted with it.
            destination.rename(staging / "previous")
        bundle.rename(destination)
    return destination


def bundle_size_megabytes(bundle):
    total = sum(path.lstat().st_size for path in bundle.rglob("*") if path.is_file())
    return total / (1024 * 1024)


def main(root=ROOT, platform=sys.platform, find_executable=shutil.which):
    try:
        check_prerequisites(root, platform, find_executable)
        bundle = build_bundle(root)
    except (InitFailure, OSError) as failure:
        print(failure, file=sys.stderr)
        return 1
    print(f"Built {bundle} ({bundle_size_megabytes(bundle):.0f} MB)")
    return 0


if __name__ == "__main__":
    # Child error text is relayed, so keep this process's own lines in order with it when piped.
    sys.stdout.reconfigure(line_buffering=True)
    sys.exit(main())

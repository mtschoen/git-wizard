"""Restore this checkout to a working state after `git clean -ffxd`.

A deep clean removes everything not tracked, which is safe by design, but several things do not
come back on their own: the git submodule checkout, the NuGet restore and the agent instruction
files the aislop installer generates. This does all three on Windows, Linux and macOS and reports any
prerequisite it cannot install for you. `--build` also builds MFTLib (managed, and native except on
macOS) and the solution by running the same `ci/gates.sh native` and `ci/gates.sh build` recipes CI runs.

The entry points `init.ps1`, `init.sh` and `init.bat` find Python and forward here.
Every step is idempotent, so it is safe to run at any time.
"""

import argparse
import os
import shutil
import subprocess
import sys
from pathlib import Path

from bash_resolution import resolve_bash

ROOT = Path(__file__).resolve().parent.parent
SUBMODULE = "external/MFTLib"
SOLUTION = "git-wizard.slnx"
SETTINGS = ".claude/settings.json"
# `git submodule status` prefixes a line with '-' for an uninitialized submodule, '+' when the
# checked-out commit differs from the one recorded in the index and 'U' for a merge conflict.
OUT_OF_SYNC_MARKERS = "-+U"
LINUX_NATIVE_TOOLS = {
    "cmake": "required to build external/MFTLib's native library on Linux",
    "ninja": "required to build external/MFTLib's native library on Linux",
    "g++": "required to build external/MFTLib's native library on Linux",
}
AISLOP_MISSING = (
    "aislop - see the quality gate section of AGENTS.md for the pinned install command"
)
MSBUILD_MISSING = "Visual Studio with the MSVC C++ workload - required to build external/MFTLib/MFTLibNative.vcxproj"
DOTNET_MISSING = "dotnet SDK 10 - https://dotnet.microsoft.com/download"


NEXT_STEP_WINDOWS = "Next: .\\init.ps1 -Build (.\\init.bat -Build from cmd.exe),\n      or .\\scripts\\run-coverage.ps1 for the full test run."
NEXT_STEP_LINUX = "Next: ./init.sh --build, or dotnet test GitWizardTests/GitWizardTests.csproj for the test suite."


class InitFailure(Exception):
    """A step failed; the message is the one line the operator needs."""


def is_windows():
    return os.name == "nt"


def is_macos():
    return sys.platform == "darwin"


def child_environment():
    # The SDK's first-run setup would otherwise install a development certificate in the
    # current-user certificate store, which an isolated profile does not redirect.
    return {**os.environ, "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false"}


def run_command(command, root, capture=False):
    return subprocess.run(
        command,
        cwd=root,
        env=child_environment(),
        capture_output=capture,
        text=True,
        encoding="utf-8",
        errors="replace",
        check=False,
    )


def require_success(command, root, failure_message):
    if run_command(command, root).returncode != 0:
        raise InitFailure(failure_message)


def tool_version(executable, arguments, root):
    result = run_command([executable, *arguments], root, capture=True)
    lines = result.stdout.strip().splitlines() if result.returncode == 0 else []
    return lines[0] if lines else "present"


def check_prerequisites(root, find_executable=None, windows=None, macos=None):
    """Print the prerequisite report; return (dotnet, aislop, missing descriptions)."""
    find_executable = find_executable or shutil.which
    windows = is_windows() if windows is None else windows
    macos = is_macos() if macos is None else macos
    missing = []
    print("Checking prerequisites...")
    dotnet = find_executable("dotnet")
    if dotnet:
        print(f"  {'dotnet SDK':<20} {tool_version(dotnet, ['--version'], root)}")
    else:
        print(f"  {'dotnet SDK':<20} MISSING")
        missing.append(DOTNET_MISSING)
    if not windows and not macos:
        for tool, reason in LINUX_NATIVE_TOOLS.items():
            if find_executable(tool):
                print(f"  {tool:<20} present")
            else:
                print(f"  {tool:<20} MISSING")
                missing.append(f"{tool} - {reason}")
    if windows:
        missing.extend(check_msbuild(root, find_executable))
    aislop = find_executable("aislop")
    if aislop:
        print(f"  {'aislop':<20} {tool_version(aislop, ['--version'], root)}")
    else:
        print(f"  {'aislop':<20} MISSING")
        missing.append(AISLOP_MISSING)
    print()
    return dotnet, aislop, missing


def check_msbuild(root, find_executable):
    """Report MSBuild through the discovery `ci/windows-gates.ps1` owns; return missing descriptions."""
    shell = find_executable("pwsh") or find_executable("powershell")
    found = None
    if shell:
        command = [shell, "-NoProfile", "-ExecutionPolicy", "Bypass", "-File"]
        result = run_command(
            [*command, "ci/windows-gates.ps1", "msbuild"], root, capture=True
        )
        lines = result.stdout.strip().splitlines() if result.returncode == 0 else []
        found = lines[-1] if lines else None
    if found:
        print(f"  {'MSBuild (MSVC)':<20} {found}")
        return []
    print(f"  {'MSBuild (MSVC)':<20} MISSING")
    return [MSBUILD_MISSING]


def report_missing(missing):
    if missing:
        print()
        print("Missing prerequisites (install manually):")
        for prerequisite in missing:
            print(f"  - {prerequisite}")


def sync_submodule(root):
    # A populated submodule directory does not mean a synced one: merging a base branch that moved
    # the gitlink leaves the working tree at the previous commit until the submodule is updated
    # again, so the sync runs unconditionally. It is a fast no-op when the submodule already
    # matches the pinned commit and a real correction when it does not.
    print(f"Synchronizing {SUBMODULE} submodule...")
    require_success(
        ["git", "submodule", "update", "--init", "--recursive"],
        root,
        "Submodule checkout failed.",
    )
    status = run_command(
        ["git", "submodule", "status", "--", SUBMODULE], root, capture=True
    )
    out_of_sync = [
        line
        for line in status.stdout.splitlines()
        if line[:1] in OUT_OF_SYNC_MARKERS and line
    ]
    if status.returncode != 0 or out_of_sync:
        detail = "".join(f"\n  {line}" for line in out_of_sync)
        raise InitFailure(
            f"{SUBMODULE} submodule did not sync to the pinned commit:{detail}"
        )


def restore_packages(root):
    print()
    print("Restoring NuGet packages...")
    # git-wizard.slnx lists only the managed projects (MFTLib is consumed as a built assembly via
    # HintPath, not a ProjectReference), so restoring the solution is equivalent to restoring each
    # project and matches what the CI jobs do.
    require_success(["dotnet", "restore", SOLUTION], root, "Restore failed.")


def restore_agent_files(root, aislop):
    print()
    if not aislop:
        print("Skipping agent instruction files: aislop is not installed.")
        print("Once installed, run: aislop hook install claude --project")
        return False
    print("Restoring agent instruction files...")
    require_success(
        [aislop, "hook", "install", "claude", "--project"],
        root,
        "aislop hook install failed.",
    )
    normalize_settings_endings(root)
    return True


def normalize_settings_endings(root):
    # The installer also rewrites the tracked .claude/settings.json with LF endings. The content is
    # unchanged, so `git diff` sees nothing while `git status` reports the file as modified. Restore
    # it only in that exact case: a real edit produces a content diff and is left alone.
    has_content_change = (
        run_command(["git", "diff", "--quiet", "--", SETTINGS], root).returncode != 0
    )
    status = run_command(
        ["git", "status", "--porcelain", "--", SETTINGS], root, capture=True
    )
    if not has_content_change and status.stdout.strip():
        run_command(["git", "restore", "--", SETTINGS], root)
        print(f"Normalized line endings the installer left in {SETTINGS}.")


def build_prerequisite_failure(find_executable=None, windows=None):
    """Return what is missing for `ci/gates.sh native` and `build`, or None."""
    find_executable = find_executable or shutil.which
    windows = is_windows() if windows is None else windows
    try:
        resolve_bash()
    except FileNotFoundError as error:
        return f"Cannot build: {error}"
    if windows and not find_executable("pwsh"):
        return "Cannot build: PowerShell 7 (pwsh) is required; ci/gates.sh native runs ci/windows-gates.ps1 with it."
    return None


def build(root):
    failure = build_prerequisite_failure()
    if failure:
        raise InitFailure(failure)
    bash = resolve_bash()
    print()
    print("Building MFTLib...")
    require_success([bash, "ci/gates.sh", "native"], root, "MFTLib build failed.")
    print()
    print("Building solution (Release)...")
    require_success([bash, "ci/gates.sh", "build"], root, "Solution build failed.")


def parse_arguments(arguments):
    parser = argparse.ArgumentParser(
        description="Restore this checkout after `git clean -ffxd`.",
        allow_abbrev=False,
    )
    parser.add_argument(
        "--build",
        action="store_true",
        help="also build MFTLib and the solution (Release) via ci/gates.sh",
    )
    return parser.parse_args(arguments)


def main(arguments=None, root=ROOT):
    options = parse_arguments(sys.argv[1:] if arguments is None else arguments)
    dotnet, aislop, missing = check_prerequisites(root)
    if not dotnet:
        print("Cannot continue without the dotnet SDK.", file=sys.stderr)
        report_missing(missing)
        return 1
    completed = []
    try:
        sync_submodule(root)
        completed.append(f"{SUBMODULE} submodule synced")
        restore_packages(root)
        completed.append("NuGet packages restored")
        if restore_agent_files(root, aislop):
            completed.append(".claude/AISLOP.md and .claude/CLAUDE.md restored")
        if options.build:
            build(root)
            completed.append("MFTLib and solution built (Release)")
    except InitFailure as failure:
        print(failure, file=sys.stderr)
        return 1
    print()
    print("Done.")
    for step in completed:
        print(f"  {step}")
    report_missing(missing)
    if not options.build:
        print()
        print(NEXT_STEP_WINDOWS if is_windows() else NEXT_STEP_LINUX)
    return 0


if __name__ == "__main__":
    # Child output is inherited, so keep this process's own lines in order with it when piped.
    sys.stdout.reconfigure(line_buffering=True)
    sys.exit(main())

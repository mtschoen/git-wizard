#!/usr/bin/env bash
# init.sh - restore this checkout to a working state after `git clean -ffxd`.
#
# A deep clean removes everything not tracked, which is safe by design - but
# several things do not come back on their own: the git submodule checkout,
# the NuGet restore, and the agent instruction files the aislop installer
# generates. This does all three, and reports any prerequisite it cannot
# install for you.
#
# Usage:
#   git clean -ffxd && ./init.sh
#   git clean -ffxd && ./init.sh --build    # also build native (cmake/ninja) + managed
#
# Safe to run at any time; every step is idempotent.
# Windows equivalent: init.ps1

set -eu
set -o pipefail

# The SDK's first-run setup would otherwise install a development certificate in the
# current-user certificate store, which an isolated profile does not redirect.
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
BUILD=0

for arg in "$@"; do
    case "$arg" in
        --build) BUILD=1 ;;
        -h|--help) sed -n '2,15p' "${BASH_SOURCE[0]}"; exit 0 ;;
        *) echo "unknown flag: $arg" >&2; exit 2 ;;
    esac
done

missing=()
completed=()

have() { command -v "$1" >/dev/null 2>&1; }

echo "Checking prerequisites..."

if have dotnet; then
    printf '  %-20s %s\n' "dotnet SDK" "$(dotnet --version 2>/dev/null)"
else
    printf '  %-20s %s\n' "dotnet SDK" "MISSING"
    missing+=("dotnet SDK 10 - https://dotnet.microsoft.com/download")
fi

for tool in cmake ninja; do
    if have "$tool"; then
        printf '  %-20s %s\n' "$tool" "present"
    else
        printf '  %-20s %s\n' "$tool" "MISSING"
        missing+=("$tool - required to build external/MFTLib's native library on Linux")
    fi
done

if have g++; then
    printf '  %-20s %s\n' "g++" "$(g++ -dumpversion 2>/dev/null)"
else
    printf '  %-20s %s\n' "g++" "MISSING"
    missing+=("g++ - required to build external/MFTLib's native library on Linux")
fi

if have aislop; then
    printf '  %-20s %s\n' "aislop" "$(aislop --version 2>/dev/null)"
    aislop_available=1
else
    printf '  %-20s %s\n' "aislop" "missing"
    missing+=("aislop - see the quality gate section of AGENTS.md for the pinned install command")
    aislop_available=0
fi

echo

if ! have dotnet; then
    echo "Cannot continue without the dotnet SDK." >&2
    exit 1
fi

# external/MFTLib is a git submodule that a fresh clone or a post-clean checkout
# leaves empty. Nothing here builds until it is checked out, so restore it
# unconditionally rather than only under --build.
if [ ! -f "$ROOT/external/MFTLib/MFTLib/MFTLib.csproj" ]; then
    echo "Initializing external/MFTLib submodule..."
    git -C "$ROOT" submodule update --init --recursive
    completed+=("external/MFTLib submodule checked out")
fi

# Restore git-wizard.slnx as a whole, as the Linux CI job does (ci/gates.sh restore).
echo
echo "Restoring NuGet packages..."
dotnet restore "$ROOT/git-wizard.slnx"
completed+=("NuGet packages restored")

if [ "$aislop_available" -eq 1 ]; then
    echo
    echo "Restoring agent instruction files..."
    (cd "$ROOT" && aislop hook install claude --project)
    completed+=(".claude/AISLOP.md and .claude/CLAUDE.md restored")
else
    echo
    echo "Skipping agent instruction files: aislop is not installed."
    echo "Once installed, run: aislop hook install claude --project"
fi

if [ "$BUILD" -eq 1 ]; then
    if ! have cmake || ! have ninja; then
        echo "Cannot build: cmake and ninja are required." >&2
        exit 1
    fi

    echo
    echo "Building MFTLib native library..."
    cmake -S "$ROOT/external/MFTLib/MFTLibNative" -B "$ROOT/external/MFTLib/build-linux" -G Ninja -DCMAKE_BUILD_TYPE=Release
    cmake --build "$ROOT/external/MFTLib/build-linux"

    echo
    echo "Building MFTLib managed projects..."
    dotnet build "$ROOT/external/MFTLib/MFTLib/MFTLib.csproj" -c Release -p:Platform=x64
    dotnet build "$ROOT/external/MFTLib/MFTLibTestExtensions/MFTLibTestExtensions.csproj" -c Release -p:Platform=x64

    echo
    echo "Building git-wizard..."
    dotnet build "$ROOT/git-wizard.slnx" -c Release --no-restore
    completed+=("MFTLib and git-wizard built (Release)")
fi

echo
echo "Done."
for step in "${completed[@]}"; do
    echo "  $step"
done

if [ "${#missing[@]}" -gt 0 ]; then
    echo
    echo "Missing prerequisites (install manually):"
    for item in "${missing[@]}"; do
        echo "  - $item"
    done
fi

if [ "$BUILD" -eq 0 ]; then
    echo
    echo "Next: ./init.sh --build, or dotnet test GitWizardTests/GitWizardTests.csproj for the test suite."
fi

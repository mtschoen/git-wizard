#!/usr/bin/env bash
# Gate recipes shared by CI and tools/ci-preflight.sh.
set -euo pipefail
# The SDK's first-run setup would otherwise install a development certificate in the
# current-user certificate store, which an isolated profile does not redirect.
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false
cd "$(dirname "${BASH_SOURCE[0]}")/.."
projects=(GitWizard/GitWizard.csproj git-wizard/git-wizard.csproj GitWizardUI/GitWizardUI.csproj GitWizardTests/GitWizardTests.csproj)
windows=false
case "$(uname -s)" in MINGW*|MSYS*|CYGWIN*) windows=true ;; esac
# Linux restores run in locked mode against packages.lock.json, which keeps a warm
# restore off the network (the lock files are Linux-generated; see Directory.Build.props).
locked_mode=()
if ! $windows; then locked_mode=(-p:RestoreLockedMode=true); fi
python_command=python3
if $windows || ! command -v python3 > /dev/null; then python_command=python; fi
case "${1:?gate required}" in
    native)
        if $windows; then
            pwsh -NoProfile -File ci/windows-gates.ps1 native
        else
            cmake -S external/MFTLib/MFTLibNative -B external/MFTLib/build-linux -G Ninja -DCMAKE_BUILD_TYPE=Release
            cmake --build external/MFTLib/build-linux
        fi
        # GitWizard ships MFTLib's assembly and symbols from this gate, but on Gitea CI the submodule's
        # ../MFTLib.git origin resolves to this forge, which SourceLink.GitHub cannot map. Those builds
        # already lacked usable SourceLink, so this gate intentionally omits it rather than warn with an
        # empty source link.
        dotnet build external/MFTLib/MFTLib/MFTLib.csproj -c Release -p:Platform=x64 -p:EnableSourceLink=false "${locked_mode[@]}"
        dotnet build external/MFTLib/MFTLibTestExtensions/MFTLibTestExtensions.csproj -c Release -p:Platform=x64 -p:EnableSourceLink=false "${locked_mode[@]}"
        ;;
    restore|build)
        operation=$1
        arguments=()
        if [[ "$operation" == build ]]; then arguments=(-c Release --no-restore); fi
        if [[ "$operation" == restore ]]; then arguments=("${locked_mode[@]}"); fi
        if $windows; then
            dotnet "$operation" git-wizard.slnx "${arguments[@]}"
        else
            failure=0
            for project in "${projects[@]}"; do
                dotnet "$operation" "$project" "${arguments[@]}" || failure=1
            done
            exit "$failure"
        fi
        ;;
    format) dotnet format git-wizard.slnx --verify-no-changes ;;
    inspect) pwsh -NoProfile -File ci/windows-gates.ps1 inspect ;;
    test)
        results=${CI_RESULTS_DIRECTORY:-./TestResults}
        mkdir -p "$results"
        rm -f "$results/current-test-directory"
        invocation=$(mktemp -d "$results/test-XXXXXXXX")
        basename "$invocation" > "$results/current-test-directory"
        # vstest.console kills the testhost 100 ms after ending the session, before the
        # Coverlet collector reads the hits files; a module flushed at process exit is cut
        # short (docs/testing.md, Coverage collection). The wait is an upper bound: a
        # testhost that exits promptly is not delayed.
        # MSYS otherwise converts the semicolon in the logger argument to a path list.
        VSTEST_TESTHOST_SHUTDOWN_TIMEOUT=120000 MSYS2_ARG_CONV_EXCL='*' dotnet test GitWizardTests/GitWizardTests.csproj -c Release --no-build \
            --logger 'trx;LogFileName=TestResults.trx' --results-directory "$invocation" \
            '--collect:XPlat Code Coverage'
        ;;
    coverage)
        results=${CI_RESULTS_DIRECTORY:-TestResults}
        invocation=$(cat "$results/current-test-directory")
        test -n "$invocation"
        "$python_command" ci/post-coverage-status.py --cobertura "$results/$invocation/**/coverage.cobertura.xml" \
            --gate-line 90 --summary --skip-post
        ;;
    aislop)
        # aislop's jb inspectcode pass compiles git-wizard.slnx in Debug, so CopyMFTLibNativeWindows needs the Debug native library.
        if $windows; then pwsh -NoProfile -File ci/windows-gates.ps1 native -Configuration Debug; fi
        bash ci/aislop-gate.sh
        ;;
    # CONTRACT_SCOPE=platform runs this platform's pull-request share (ci/contract_platforms.py); local preflight forces all and unset runs every test.
    contracts) "$python_command" ci/run_contracts.py --scope "${CONTRACT_SCOPE:-all}" ;;
    *) echo "Unknown gate: $1" >&2; exit 2 ;;
esac

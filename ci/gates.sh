#!/usr/bin/env bash
# Gate recipes shared by CI and tools/ci-preflight.sh.
set -euo pipefail
# The SDK's first-run setup would otherwise install a development certificate in the
# current-user certificate store, which an isolated profile does not redirect.
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false
cd "$(dirname "${BASH_SOURCE[0]}")/.."
windows=false
platform=linux
case "$(uname -s)" in
    MINGW*|MSYS*|CYGWIN*) windows=true; platform=windows ;;
    Darwin) platform=macos ;;
esac
# Linux and macOS restores run in locked mode against packages.lock.json, which keeps a warm
# restore off the network (the lock files are Linux-generated and name no runtime identifier, so
# they fit macOS too; see Directory.Build.props).
locked_mode=()
if ! $windows; then locked_mode=(-p:RestoreLockedMode=true); fi
python_command=python3
if $windows || ! command -v python3 > /dev/null; then python_command=python; fi
case "${1:?gate required}" in
    native)
        if $windows; then
            pwsh -NoProfile -File ci/windows-gates.ps1 native
        elif [[ "$platform" == linux ]]; then
            cmake -S external/MFTLib/MFTLibNative -B external/MFTLib/build/linux -G Ninja -DCMAKE_BUILD_TYPE=Release
            cmake --build external/MFTLib/build/linux
        fi
        # MFTLib has no macOS native library, and its Platform=x64 makes MFTLibTestExtensions an x64
        # assembly, which an Apple Silicon test host cannot load.
        test_extensions_target=()
        if [[ "$platform" == macos ]]; then test_extensions_target=(-p:PlatformTarget=AnyCPU); fi
        # GitWizard ships MFTLib's assembly and symbols from this gate, but on Gitea CI the submodule's
        # ../MFTLib.git origin resolves to this forge, which SourceLink.GitHub cannot map. Those builds
        # already lacked usable SourceLink, so this gate intentionally omits it rather than warn with an
        # empty source link.
        dotnet build external/MFTLib/MFTLib/MFTLib.csproj -c Release -p:Platform=x64 -p:EnableSourceLink=false ${locked_mode[@]+"${locked_mode[@]}"}
        dotnet build external/MFTLib/MFTLibTestExtensions/MFTLibTestExtensions.csproj -c Release -p:Platform=x64 -p:EnableSourceLink=false \
            ${locked_mode[@]+"${locked_mode[@]}"} ${test_extensions_target[@]+"${test_extensions_target[@]}"}
        ;;
    restore|build)
        operation=$1
        arguments=()
        if [[ "$operation" == build ]]; then arguments=(-c Release --no-restore); fi
        if [[ "$operation" == restore ]]; then arguments=(${locked_mode[@]+"${locked_mode[@]}"}); fi
        dotnet "$operation" git-wizard.slnx ${arguments[@]+"${arguments[@]}"}
        ;;
    format) dotnet format git-wizard.slnx --verify-no-changes ;;
    inspect) pwsh -NoProfile -File ci/windows-gates.ps1 inspect ;;
    ruff)
        if [[ "$(ruff --version)" != 'ruff 0.17.1' ]]; then
            echo 'Ruff 0.17.1 is required on PATH.' >&2
            exit 1
        fi
        git ls-files --deduplicate -z -- '*.py' '*.pyi' ':(exclude)external/**' |
            xargs -0 -r ruff check --isolated --no-cache --
        ;;
    powershell-lint)
        if ! command -v pwsh > /dev/null; then
            echo 'PowerShell 7 and PSScriptAnalyzer 1.25.0 are required.' >&2
            exit 1
        fi
        pwsh -NoProfile -NonInteractive -File ci/powershell-lint.ps1
        ;;
    shellcheck)
        shellcheck_version=$(shellcheck --version)
        if ! grep -Fxq 'version: 0.9.0' <<< "$shellcheck_version"; then
            echo 'ShellCheck 0.9.0 is required for the advisory scan.' >&2
            exit 1
        fi
        git ls-files --deduplicate -z -- '*.sh' '*.bash' .preview/up .preview/down ':(exclude)external/**' |
            xargs -0 -r shellcheck --format=gcc --
        ;;
    test)
        # Main pushes drop coverage instrumentation (CI_COLLECT_COVERAGE=false); pull requests, merge-train
        # pushes, the nightly run and local runs collect it.
        collect=('--collect:XPlat Code Coverage')
        if [[ "${CI_COLLECT_COVERAGE:-true}" == false ]]; then collect=(); fi
        results=${CI_RESULTS_DIRECTORY:-./TestResults}
        mkdir -p "$results"
        rm -f "$results/current-test-directory"
        invocation=$(mktemp -d "$results/test-XXXXXXXX")
        basename "$invocation" > "$results/current-test-directory"
        # Fast excludes the Slow category (single tests of one second or more in the parallel CI run, docs/testing.md);
        # pull requests, main pushes, merge-train pushes and local runs use it. The nightly run and manual dispatches
        # set CI_TEST_SELECTION=full to include Slow.
        case "${CI_TEST_SELECTION:-fast}" in
            fast) speed_filter='Category!=Slow' ;;
            full) speed_filter='' ;;
            *) echo "CI_TEST_SELECTION must be fast or full, not ${CI_TEST_SELECTION}" >&2; exit 2 ;;
        esac
        # The core job excludes the OsSpecific category and each satellite job selects it (docs/testing.md).
        # The nightly run, manual dispatches and local runs apply no OS category filter.
        case "${CI_TEST_SCOPE:-all}" in
            all) scope_filter='' ;;
            core) scope_filter='Category!=OsSpecific' ;;
            os-specific) scope_filter='Category=OsSpecific' ;;
            *) echo "CI_TEST_SCOPE must be all, core or os-specific, not ${CI_TEST_SCOPE}" >&2; exit 2 ;;
        esac
        # Always exclude RequiresAdmin, even in elevated shells. Attended elevation uses scripts/run-coverage.ps1.
        filter='Category!=RequiresAdmin'
        if [[ -n "$speed_filter" ]]; then filter="$speed_filter&$filter"; fi
        if [[ -n "$scope_filter" ]]; then filter="$scope_filter&$filter"; fi
        # vstest.console kills the testhost 100 ms after ending the session, before the
        # Coverlet collector reads the hits files; a module flushed at process exit is cut
        # short (docs/testing.md, Coverage collection). The wait is an upper bound: a
        # testhost that exits promptly is not delayed.
        # MSYS otherwise converts the semicolon in the logger argument to a path list.
        VSTEST_TESTHOST_SHUTDOWN_TIMEOUT=120000 MSYS2_ARG_CONV_EXCL='*' dotnet test GitWizardTests/GitWizardTests.csproj -c Release --no-build \
            --logger 'trx;LogFileName=TestResults.trx' --results-directory "$invocation" \
            --filter "$filter" ${collect[@]+"${collect[@]}"}
        ;;
    # Advisory summary for pull requests, merge-train pushes and local preflight: never fails on a low figure.
    # coverage-gate is the nightly run's gate: it fails below the tracked threshold of this platform
    # (ci/coverage-thresholds.json) and when the report is unreadable.
    coverage|coverage-gate)
        results=${CI_RESULTS_DIRECTORY:-TestResults}
        invocation=$(cat "$results/current-test-directory")
        test -n "$invocation"
        if [[ "$1" == coverage-gate ]]; then
            gate=(--gate-measurement "$platform")
        else
            gate=(--advisory)
        fi
        "$python_command" ci/post-coverage-status.py --cobertura "$results/$invocation/**/coverage.cobertura.xml" \
            "${gate[@]}" --summary --skip-post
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

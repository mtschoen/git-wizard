# Maintained developer tools

Only redundant code is deleted. A developer tool is not redundant because
nothing in production or CI calls it. If a tool has no CI use, add a CI check
instead of deleting it.

The table is checked against every `.ps1`, `.sh`, and `.py` below `scripts/`,
including nested directories. Add a row whenever a tool is added, and remove
the row only when an approved redundant tool is removed. Each row records its
purpose, operator, and executable CI check.

| Tool | Purpose | Who runs it | CI coverage |
| --- | --- | --- | --- |
| `scripts/update-screenshots.ps1` | Regenerate the Avalonia screenshot from three synthetic repositories, with optional JSON interaction frames via `-StepsPath` (see [steps format](testing.md#scripted-interaction-frames)) | Maintainers and Windows CI | PowerShell parser; ScreenshotStepsTests; Generate headless screenshot with 180-second capture timeout; required GitWizardUI-screenshot artifact |
| `scripts/cli-live-smoke.ps1` | Verify elevated CLI watch behavior against scratch repositories | Attended Windows operator | PowerShell parser; ci/script-tests/cli-live-smoke.tests.ps1 |
| `scripts/cli-verb-matrix.ps1` | Run every unelevated git-wizard CLI command and option against throwaway repositories and a throwaway `GITWIZARD_HOME`, failing when the help text lists a command or option with no row or reasoned exclusion | Maintainers and reviewers after CLI parsing, dispatch or command changes | PowerShell parser; ci/script-tests/cli-verb-matrix.tests.ps1 |
| `scripts/cli-verb-matrix.helpers.ps1` | Job-object process launcher, usage and coverage parsing, row scope guard and git fixture builder, dot-sourced by the matrix | Dot-sourced by the matrix and its self-tests | PowerShell parser; ci/script-tests/cli-verb-matrix.tests.ps1 |
| `scripts/cli-verb-matrix.rows.ps1` | The matrix rows and the reasoned exclusions (`--watch` and `--setup-defender` elevate) | Dot-sourced by the matrix and its self-tests | PowerShell parser; ci/script-tests/cli-verb-matrix.tests.ps1 |
| `scripts/ui-live-timing.ps1` | Measure Live readiness and check toolbar layout | Attended Windows operator | PowerShell parser; ci/script-tests/ui-live-timing.tests.ps1 |
| `scripts/run-coverage.ps1` | Run local NUnit coverage with optional attended elevated tests, behind the elevation heads-up | Maintainers | PowerShell parser; ci/script-tests/elevation-heads-up.tests.ps1; ci/script-tests/run-coverage.tests.ps1 |
| `scripts/elevation-heads-up.ps1` | Show the system-modal heads-up dialog and make the single elevated launch for the scripts | Dot-sourced by scripts that elevate | PowerShell parser; ci/script-tests/elevation-heads-up.tests.ps1 |
| `scripts/run-preview.ps1` | Download and launch a published desktop preview | Maintainers on Windows or Linux with PowerShell | PowerShell parser |
| `scripts/run-preview.sh` | Download and launch a published Linux desktop preview | Linux maintainers | bash -n |
| `scripts/verify-windows.sh` | Run remote Windows non-admin verification (`HOST` and `REMOTE` are required environment variables) | Maintainers with an authorized Windows host | bash -n; ci/test_verify_windows.py |
| `scripts/format-on-save.py` | Apply C# whitespace formatting after edits | Claude/AGY hooks and maintainers | python -m py_compile; ci/test_format_on_save.py |
| `scripts/generate_test_report.py` | Generate the deterministic CI summary from TRX and Cobertura artifacts | CI publish-report and maintainers with an explicit output path | Python parser; ci/test_generate_test_report.py |
| `scripts/build_macos_app.py` | Build `artifacts/macos/GitWizard.app`: self-contained publish for this Mac, icon from `appicon.png`, ad hoc signature | Maintainers on a Mac | ci/test_build_macos_app.py; Python syntax check in ci/test_developer_tools.py |

## CLI verb matrix

`scripts/cli-verb-matrix.ps1` runs a Release `git-wizard.exe` on Windows or `git-wizard` on Linux (build it with
`dotnet build git-wizard/git-wizard.csproj -c Release`; `-p:Platform` moves the output) once per row in
`scripts/cli-verb-matrix.rows.ps1` and checks each exit code and output. It sets `GITWIZARD_HOME` to a
temporary folder seeded with a configuration that searches only three throwaway repositories (`clean`,
`dirty`, `prunable`), each with its own bare remote, and deletes that folder on every exit path.
The scan-only rows compare stdout with the exact expected fixture paths, so additional paths fail the check.
On Windows a job object terminates every process the run starts. Before starting the output drain window, the
matrix makes a bounded wait on the process handles it opened from a job-member snapshot. A row whose output
capture does not drain fails; its diagnostic names the unfinished stream and counts unconfirmed exits among the
processes checked. A zero count cannot rule out a pipe holder outside the job, absent from the snapshot or
without an accessible process handle. The matrix fails when `--help` (root and each subcommand) lists a
command or option that no row runs and no exclusion explains, and when a row or exclusion names something
no longer listed.

Safety rules, enforced when the rows are defined: every discovering row (`check` judges the one path it is given and never discovers) carries `--no-mft`, because an MFT
scan starts MFTLib's elevated journal broker. Shared options work before or after a subcommand. Rows
without `--paths` use only the isolated home's seeded search paths; no built-in `~/.pr-crew/repos`
clone root is added. `--watch` and
`--setup-defender` are excluded because they elevate. The `--delete-all-local-files` row removes the seeded
configuration, so it is the last row. Self-tests are `ci/script-tests/cli-verb-matrix.tests.ps1`, run by
`ci/check-developer-tools.ps1`.

## Dispatcher watchdog

`GitWizardUI/Services/DispatcherWatchdog.cs` measures synchronous dispatcher
callback time and writes one `Trace.WriteLine` warning for each callback over
500 ms. Measurement and Trace warnings are active in both Debug and Release.
Async dispatcher callbacks measure only the synchronous segment before the
first await, so dialog waits are not counted as UI stalls. Attended
`scripts/ui-live-timing.ps1` runs can read the `[DispatcherWatchdog]` Trace
output. CI gates only the deterministic `DispatcherWatchdogTests` using
`ControlledDelayClock`, never real wall-clock callback durations.

Run `bash tools/ci-preflight.sh --only contracts` for the shared contract
suite. Linux checks inventory, Bash/Python syntax, and Python behavior.
PowerShell syntax and portable helper checks run on Linux when pwsh is available;
otherwise they are explicitly skipped there. Windows CI requires PowerShell 7 and
checks every PowerShell tool before running each helper self-test in a separate
process. The matrix's Windows job-object, exited-parent orphan cleanup,
suspended-launch, and generated `.cmd` integration assertions run only on Windows.
Non-Windows process-tree cleanup cannot terminate an orphaned descendant after its
parent has exited, so those ownership guarantees remain Windows-only; live-parent
timeout and tracked-process cleanup checks remain portable. Missing required
interpreters fail their host's gate. On Windows, run the shared
command from Git Bash. For direct native-Python discovery from PowerShell, use
the `usr\bin` setup in [CI and release](ci-and-release.md#local-ci-preflight);
Git's `bin` launcher is not interchangeable for the extensionless fixtures.

`-FunctionsOnly` on the CLI-smoke and UI-timing scripts loads reusable logic
without starting attended work. These tests do not establish real UAC,
journal, desktop, remote-host, registry-download, or coverage behavior.
The attended procedures remain in [the manual test plan](manual-test-plan.md).

The screenshot wrapper redirects GITWIZARD_HOME to a three-repository fixture
and sets GITWIZARD_NO_MFT=1. The `ci.yml` screenshot step uses it, imposes a
10-minute step deadline in addition to its capture timeout, and writes a
nonempty PNG for the upload step. Never run screenshot capture against real repositories.

## CLI ordering checks

The CLI ordering checks in `git-wizard/UpdateHandler.cs` diagnose callback ordering:
`[SKIPPED] Submodule parent not created yet`, `[SKIPPED] Uninitialized submodule parent
not created yet`, and `[MISSING] Refresh completed but item not created`. They are
collected even in silent runs, shown after the human run summary, and serialized in
`run.warnings` for JSON and saved reports. `UpdateHandlerTests` exercises each check;
`MultipleProgress_Updates_AreThreadSafe` additionally guards progress-lock ownership
under concurrent updates. These diagnostics are maintained runtime tooling, not dead
code merely because their consumer is the run summary.

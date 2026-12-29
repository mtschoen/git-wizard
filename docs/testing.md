# Building and testing

## Build

MFTLib is a git **submodule** at `external/MFTLib`, built from source. Run
`git submodule update --init` once after cloning. `ci/gates.sh native` owns the
platform recipe; Windows delegates native compilation to `ci/windows-gates.ps1`, and macOS builds
only the managed assemblies, because MFTLib has no macOS native library.
`Directory.Build.targets` owns the assembly-reference bridge and native copying.
Use these files rather than copying a machine-specific MSBuild path.

`ci/init.py`, `ci/gates.sh`, `scripts/run-coverage.ps1` and `scripts/update-screenshots.ps1`
set `DOTNET_GENERATE_ASPNET_CERTIFICATE=false` before invoking the SDK. The coverage script
also sets it inside its elevated runner, and `scripts/verify-windows.sh` sets it in the preamble shared by
every remote PowerShell step because a caller's environment does not reach the remote process. This opt-out applies to those script invocations.
For direct `dotnet` commands in an isolated run, set the variable in the calling environment
before the first SDK invocation, including restore or build. Redirecting the profile does
not isolate the Windows current-user certificate store.

```bash
export DOTNET_GENERATE_ASPNET_CERTIFICATE=false
git submodule update --init
bash ci/gates.sh native
dotnet restore git-wizard.slnx
dotnet build git-wizard.slnx -c Release --no-restore
```

Keep `--no-restore` on Linux and macOS. `Avalonia.Diagnostics` is a Debug-only package, so the restore
inside a plain `dotnet build -c Release` rewrites `GitWizardUI/packages.lock.json` without it, while the
default Debug restore matches the lock file.

Every git-wizard project consumes MFTLib as a built **assembly** (a HintPath `<Reference>` in the
repo-root `Directory.Build.targets`), not a `<ProjectReference>` - a `ProjectReference` would drag
the native `.vcxproj` into every consumer's `dotnet` build graph, which `dotnet` cannot load
(MSB4278). `Directory.Build.targets` also copies the built native library beside each project's
output on Windows and Linux. `dotnet publish` works normally against the source-built submodule -
there is no publish guard. The header of `Directory.Build.targets` carries the retire-to-NuGet
note (swap to a `PackageReference` when MFTLib `0.3.0` ships); see it for the exact steps rather
than duplicating them here. The bridge resolves both managed assemblies from their `net10.0`
output directories, controlled by `_MFTLibTfm`, and fails before reference resolution if either
required assembly is missing. Only `GitWizardTests` references `MFTLibTestExtensions`.

## NUnit and evidence retention

The assembly uses `ParallelScope.Fixtures` with four NUnit workers. Tests within
each fixture remain sequential. A fixture that writes process-wide state carries
`[NonParallelizable]` at class level, including writers reached through helpers or
product entry points. Method-level attributes do not isolate the whole fixture.
Process-wide state includes `GitWizardLog` sinks, modes and file-writer lifecycle;
environment variables (including `GITWIZARD_HOME`, `GIT_TRACE2_EVENT` and `HOME`);
`LocalFilesSandbox` and other local-files redirects; shared configuration/report
caches and files; static hooks, overrides and journal observation scopes; console
streams; the current directory; and Windows process-token privileges (including
`DeniedDirectory`). Child-process environment changes on `ProcessStartInfo` alone
do not change the parent process environment, but writes to inherited shared home
files still require isolation.

Assembly setup sets `GitWizardLog.SilentMode = true` once, so a fixture needs no
per-fixture write and that write alone no longer forces it to run serially. A serial
fixture that needs the default sets `SilentMode = false` itself and restores `true`
in teardown. `CliParser.Parse` writes `SilentMode` (false unless `--silent`), so a
fixture that calls it is serial and restores `true` in teardown.

A fixture with an `[AvaloniaTest]` or `[AvaloniaTheory]` method is `[NonParallelizable]` too. Each headless
dispatch resets the process-wide `Dispatcher.UIThread` and binds the platform afterwards. A thread outside the
session that reads it in between leaves a dispatcher that cannot push a frame, and the test fails with
`PlatformNotSupportedException`. `AvaloniaFixtureIsolationTests` enforces the attribute.

NUnit runs non-parallel fixtures in exclusive shifts, separate from parallel
fixtures, so readers do not also need marking solely because an exclusive fixture
writes the state they read. Assembly setup establishes the isolated fallback home
before fixtures begin and tears it down after they finish. See NUnit's
[parallel execution scheduling](https://docs.nunit.org/articles/nunit/technical-notes/usage/Framework-Parallel-Test-Execution.html).

Windows measurement (CHONKERS, 2026-11-10, Release, `dotnet test --no-build -c Release`,
runsettings-default coverage collection, `VSTEST_TESTHOST_SHUTDOWN_TIMEOUT=120000`):
the serial baseline took 200.82 seconds (3m 20.82s). Ten consecutive four-worker
full runs took a median 183.82 seconds (3m 03.82s), ranging from 171.55 to 211.23
seconds; the final run took 182.58 seconds. Every run retained the baseline's exact
test-name/outcome multiset: 2,322 passed and zero failed. The runner summary reports
three skipped; TRX includes all 82 `NotExecuted` platform/explicit cases, for 2,404
entries. These are local observations, not a cross-platform CI speedup claim.

To **run the NUnit suite**, build first, then run tests with `--no-build` (a plain `dotnet test`
re-invokes the build). Use the same configuration as the successful build. Assembly setup
creates a unique run directory beneath an explicit, writable `GITWIZARD_HOME` and teardown
attempts to remove that child. Without `GITWIZARD_HOME`, setup uses `Environment.SpecialFolder.UserProfile`;
on Windows, changing `HOME` or `USERPROFILE` does not move that known folder, so an unredirected
run needs a writable profile.

For an isolated Windows run, set writable scratch `GITWIZARD_HOME` and `TEMP` outside the
checkout, and give each run its own results directory:

```powershell
$results = Join-Path $env:TEMP ("GitWizard/test-results/" + [Guid]::NewGuid().ToString('N'))
dotnet test GitWizardTests/GitWizardTests.csproj --no-build -c Release --nologo --results-directory "$results"
```

On a Mac, with the .NET 10 SDK and Python 3.10 or newer on PATH, this one command builds
and runs the full non-admin selection. A per-user SDK also needs `export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"`.

```bash
results="$HOME/Library/Caches/GitWizard/test-results/$(uuidgen)" && mkdir -p "$results/home" && ./init.sh --build &&
    GITWIZARD_HOME="$results/home" CI_RESULTS_DIRECTORY="$results" CI_TEST_SELECTION=full bash ci/gates.sh test
```

`GitWizardTests` targets x64 except on macOS (`GitWizardHostIsMacOS` in `Directory.Build.props`), where
`ci/gates.sh native` builds `MFTLibTestExtensions` for any processor to match, so no command passes `PlatformTarget`.

The results directory is deliberately outside a disposable checkout, so it survives a
`git clean -ffxd` or a worktree teardown. `GitWizardTests/coverlet.runsettings` enables TRX
logging even without a `--logger` argument. Preserve the results path VSTest prints on every
failed run before cleaning or removing a worktree; never overwrite it with a rerun. Use a unique
directory outside the checkout for full-suite and stress runs. On Linux, use a unique directory
under `${XDG_STATE_HOME:-$HOME/.local/state}/git-wizard/test-results`. CI uploads
`test-results-core`, `test-results-linux` and `test-results-windows` even when tests fail, but successful artifact
upload and download must still be verified. See [CI artifact retention](ci-and-release.md#ci-infrastructure).

Attended elevation in `scripts/` goes through `scripts/elevation-heads-up.ps1`: `Start-ElevatedProcess` first shows a system-modal `WScript.Shell.Popup` (flags 4096 + 64 + 1, so it takes the foreground and plays the information sound) naming the script, saying a UAC prompt follows and why, and listing the elevated command. OK continues; Cancel, or five minutes unanswered (Popup returns -1), stops with a clear message and a nonzero exit before any UAC prompt; a dismissal within 0.75 seconds is shown again. `scripts/run-coverage.ps1 -NonInteractive` (CI, headless) never shows the dialog and never elevates, and `MFTLIB_SAMPLE_UNATTENDED=1` makes `Start-ElevatedProcess` throw before the dialog or any launch. The dialog is the replaceable function `Invoke-ElevationPopup`; `ci/script-tests/elevation-heads-up.tests.ps1` stubs it to cover OK, Cancel, quick dismissal and timeout, and fails when the elevated verb spelling appears in any other file under `scripts/`. Do not run the elevated coverage from an agent.

For test-duration investigations, preserve the Windows and Linux `test-results-*` TRX artifacts from the same nightly or manually dispatched CI run (on pull requests and pushes each satellite's artifact holds only its `OsSpecific` tests). Rank `UnitTestResult.duration`, retaining `testName`, its `TestDefinitions` class, and outcome. Record the CI Test-step wall clock separately from TRX start-to-finish and summed test durations. Keep runner identity and coverage settings with the comparison; do not turn these observations into elapsed-time assertions in NUnit. Individual-test duration reductions do not establish a full-step improvement under runner variability; verify and record both before and after CI Test-step timestamps and linked job/TRX evidence, and retain an incomplete disposition for the tracking issue if the required full-step reduction is not demonstrated.

### OS-specific tests

A test that runs, or asserts in full, only on some operating systems carries NUnit `[Category("OsSpecific")]`, so `TestCategory!=OsSpecific` selects the tests any operating system can run and `TestCategory=OsSpecific` selects the rest. Add it when a fixture or test has `[Platform]`, a `[TestCase]` sets `IncludePlatform` or `ExcludePlatform`, or a run-time operating system check ends the test through `Assert.Ignore`, `Assume.That`, `Assert.Inconclusive` or an early `return`, directly or through a helper. Put it on the fixture when the whole fixture is restricted, else on the method (a parameterized method is tagged as a whole). A check that only selects setup or an expected value, with the test still asserting on every operating system, does not need it. `OsSpecificCategoryTests` enforces the attribute cases by reflection; mark run-time-guarded tests by hand.

`ci/gates.sh test` reads the scope from `CI_TEST_SCOPE` and combines it with the fast or full selection below:

| `CI_TEST_SCOPE` | OS category filter | Used by |
| --- | --- | --- |
| `all` (default, unset or empty) | None | The nightly run, manual dispatches, local preflight |
| `core` | `Category!=OsSpecific` | `Test (core)` on pull requests and pushes |
| `os-specific` | `Category=OsSpecific` | `Test (Linux)` and `Test (Windows)` on pull requests and pushes |

Any other value fails the gate with exit code 2. The core may run on either operating system, so an untagged test that
only works on one fails there or in the nightly. See [test jobs](ci-and-release.md#test-jobs).

### Fast and slow tests

Pull requests, main pushes and merge-train pushes use the fast selection; the nightly run and manual dispatches include slow tests. A test is slow when it takes **one second or more as a single test in the parallel CI-command run**, on either platform; it carries NUnit `[Category("Slow")]`. A class carries the category when its slow tests are at least half of its tests and at least 80 percent of its time, else each slow method does (a parameterized method is tagged as a whole). `ci/gates.sh test` adds `Category!=Slow` to the filter unless `CI_TEST_SELECTION=full` (unset or empty means fast); any other value fails the gate. A new test that takes a second or more in CI gets the category in the same pull request; never assert on elapsed time to enforce it.

`ci/gates.sh test` always applies `Category!=RequiresAdmin`, including with `CI_TEST_SELECTION=full`.
This keeps admin-only live-volume tests out of non-interactive CI and local preflight, even under an elevated
token. Use `scripts/run-coverage.ps1` or run `dotnet test` directly for attended verification.

Measurement behind the threshold ([issue 900](https://gitea.fleet.sticktoitive.net/schoen/git-wizard/issues/900), `UnitTestResult.duration` from the `test-results-linux` and `test-results-windows` artifacts of CI run 69552, a merge-train push at revision `9dc97d80`, 2,939 TRX entries per platform): the Windows job summed 405 s of test time (Test step 215 s with coverage) and Linux 77 s (Test step 49 s). The distribution is heavy-tailed because each Windows test that starts `git` processes pays process-creation cost under four parallel workers: 240 tests took 0.25 s or more (88 percent of Windows time), 141 took 1 s or more (75 percent), 59 took 2 s or more, 5 took 5 s or more. Linux has only 6 tests of 1 s or more (47 percent of its time, 3 of them 5 s or more). The union of slow tests, widened to whole classes and methods as above, is 184 tests (6.3 percent) in 13 classes and 32 methods, 78 percent of Windows and 71 percent of Linux summed test time. Re-rank with the same TRX procedure when the Windows Test step grows; per-test durations in a contended run overstate uncontended cost, so compare ranks, not absolute seconds.

`LiveWatchControllerTests.RespawnLimit_Stress` is an `[Explicit]` stress entry point that runs
the respawn-limit scenario 200 times across four concurrent workers; it is skipped by an
ordinary run and must be selected explicitly:

```powershell
dotnet test GitWizardTests/GitWizardTests.csproj --no-build -c Release --nologo `
    --filter "FullyQualifiedName=GitWizardTests.UI.LiveWatchControllerTests.RespawnLimit_Stress" `
    --results-directory "$results"
```

Do not read a passing stress run as proof that any specific historical failure reproduced; it only
demonstrates that this revised scenario is not itself racy.

Tests supply owned cache directories. `PackedIndexFixture` keeps the blocks of every index it opens in a
`MemoryCacheDirectory` (MFTLib's in-memory block store), so those tests write no block files; its `ConfigureOptions`
and `WithCache` apply it, and its disposal fails a test that created the memory cache's virtual cache directory on
disk. `CacheMode.Disabled` opens use a separate delete-on-close file, which this guard does not detect. Build the
fixture `onDisk: true` when the real block file is the subject, when production code runs the public
`CacheDirectory.InspectCached` or `DeleteCached(path)` over the directory (the cache status and clear commands), or
when a real broker scans through `BlockBrokerFixture` (broker sections are file-backed and refuse the memory store).
`GitWizardTests/TestSupport/JournalIsolationInitializer.cs`
activates journal isolation; `GlobalTestSetup` independently redirects `GITWIZARD_HOME`.
For cache and journal contracts, read MFTLib's [test isolation](../external/MFTLib/docs/test-isolation.md).

## Wall-clock ban

Real time in a test fails a correct run on a slow runner and lets a broken run pass on a fast
one. `GitWizardTests` references `Microsoft.CodeAnalysis.BannedApiAnalyzers`, and
`GitWizardTests/BannedSymbols.txt` lists the banned symbols as documentation comment IDs. The
project raises RS0030 to an error through `WarningsAsErrors`, so a banned call fails the build.
The ban has no suppressions, no `#pragma` exemptions and no baseline of grandfathered sites. A
symbol joins the list once its last test use is converted (design:
[issue 841](https://gitea.fleet.sticktoitive.net/schoen/git-wizard/issues/841);
the same rule and mechanism as MFTLib's
[wall-clock ban](../external/MFTLib/docs/test-isolation.md#wall-clock-ban)).

The sanctioned replacement depends on what the test needs time for:

| Purpose | Replacement |
| --- | --- |
| Reading the clock or measuring elapsed time (`TimeProvider.System` and `Stopwatch` too) | The production class takes a `TimeProvider`; the test passes a `FakeTimeProvider` (`Microsoft.Extensions.TimeProvider.Testing`) and reads it. `GitWizardRepository.RefreshClock` and the `ErrorLogViewModel` constructor are such seams. |
| Timers, heartbeats, intervals, throttles | The test advances the `FakeTimeProvider` with `Advance`. |
| Sleeping until something happens, or polling a condition | Await the event itself, or a `TaskCompletionSource` that the code under test or a test double completes. A double that parks until its operation is cancelled awaits `CancellationWaits.UntilCancelledAsync(token)`. |
| A timestamp the code under test only records (observation times, commit signatures, file ages) | `FixedTime.Utc` or `FixedTime.Offset`. |
| Asserting that something has not happened yet | Order the check against a gate the test controls; never against a delay. |
| Bounding a wait so a broken test cannot hang | Nothing in test code: the test host owns the bound (below). Await without a timeout; a hang ends the run with a dump naming the test. |

The test host owns the single real-time bound on a test (issue 841, stage 3).
`GitWizardTests/GitWizardTests.runsettings`, named by the test project's `RunSettingsFilePath`,
enables the VSTest blame hang collector with a 10-minute timeout, and `coverlet.runsettings`
carries the same collector so coverage-collecting runs keep the bound. After 10 minutes without
any test event, the collector writes a testhost dump, names the running tests and ends the run.
Locally the dump (`*_hang.dmp`) and the `Sequence_*.xml` naming the running tests land in the
run's results directory (`TestResults/<guid>/` beside the test project, or the `--results-directory`
you passed). CI archives only the TRX results, not the Blame attachments, so a failed CI job has no
downloadable dump; full process dumps are not uploaded by default.
NUnit's `[Timeout]` and the runsettings `DefaultTimeout` cannot abort a test on .NET 5+, and
`[CancelAfter]` is per test in code, so waits in test code are untimed and the per-site
hang-guard symbols are banned.

Banned: clock reads (`DateTime`, `DateTimeOffset`, `Environment.TickCount`,
`TimeProvider.System`), `Stopwatch`, timers, all `Task.Delay` overloads without a `TimeProvider`,
`Thread.Sleep`, timed cancellation (`CancellationTokenSource(TimeSpan)`, `CancelAfter`),
`SpinWait.SpinUntil` in every overload, every timed wait (`WaitAsync`, `Task.Wait`, `Thread.Join`,
`WaitHandle.WaitOne`, `ManualResetEventSlim.Wait`, `Barrier.SignalAndWait`, `Process.WaitForExit`)
and the framework timeout attributes and delayed constraints (`[Timeout]`, `[MaxTime]`,
`[CancelAfter]`, `Constraint.After`), plus the remaining timed symbols listed in the file.
A debounce test passes a `TimerSignalingClock` (a `FakeTimeProvider` that reports
each timer it creates) to `RepositoryWatchService` and writes batches through
`PacedVolumeChangeSource`, so it expires each window by advancing the clock. A real child
process waits through `ChildProcessWaits.WaitForExit` or `WaitForExitAsync` with the test's
cancellation token, which kills the child when the run is cancelled.
Cleanup in `TempDirectoryCleanup` retries without waiting and reports trees it cannot delete.
Assembly teardown tries again and reports any remaining failure.

After a Linux Release build, `bash ci/gates.sh contracts` compiles one scratch source in
the real test project and requires an RS0030 error at each banned call. The probe needs
the build outputs, so it does not run when CI reuses results without rebuilding the tree.

## Coverage collection

The Coverlet collector (`coverlet.collector`) instruments the assemblies in the test output
directory. Source-generated `*.g.cs` interop stubs stay in the coverage denominator and are
covered on the platform where their native entry point exists; only stubs unreachable on any
platform (`WindowsMessageBox.MessageBox`, a blocking modal dialog) carry
`[ExcludeFromCodeCoverage]`, and Linux-only `[LibraryImport]` stubs carry
`[LinuxOnlyLibraryImport]` so `GitWizardTests/coverlet.windows.runsettings` omits them on
Windows while `GitWizardTests/coverlet.runsettings` measures them on Linux.
Each instrumented module writes its hit counts to a hits file in the temporary
directory, and the collector reads those files once the session ends. Its in-process
companion flushes every module loaded at session end before the testhost reports completion.
A module it misses (one first loaded after that flush, or one whose flush failed) is flushed
only by its `ProcessExit` handler, while the testhost exits. vstest.console waits
`VSTEST_TESTHOST_SHUTDOWN_TIMEOUT` milliseconds (default 100) for the testhost to exit, kills
it, and only then lets the collector read. A write cut short leaves a hits file shorter than its
header count. The collector then logs `Failed to get coverage result` with an
`EndOfStreamException` from `Coverage.CalculateCoverage` and produces no report, even though
every test passed ([issue 531](https://gitea.fleet.sticktoitive.net/schoen/git-wizard/issues/531)).

This is a demonstrated possible mechanism, not the established cause of issue 531. The incident
remains open because its historical module and hit files cannot be recovered; a write that fails
during the in-process flush would not be helped by the timeout.

To mitigate that mechanism, every coverage-collecting `dotnet test` sets
`VSTEST_TESTHOST_SHUTDOWN_TIMEOUT=120000`:
the `ci/gates.sh test` gate used by CI and preflight on both platforms, both runs of
`scripts/run-coverage.ps1`, and the before/after procedure in
[test organization](test-organization.md). The elevated run sets the value inside its own runner
script, because UAC does not pass the caller's environment to the elevated process. The value is
an upper bound: vstest stops waiting as soon as the testhost exits. `ci/test_coverage_collection.py`
and `ci/script-tests/run-coverage.tests.ps1` fail if a collecting run loses the setting. A plain
`dotnet test` still collects through `GitWizardTests/coverlet.runsettings` without it, so read
coverage only from those runs. Raw `dotnet test` coverage runs without `VSTEST_TESTHOST_SHUTDOWN_TIMEOUT=120000`
are out of scope; reopen [issue 931](https://gitea.fleet.sticktoitive.net/schoen/git-wizard/issues/931) only on a
sighting from `ci/gates.sh test` or with `VSTEST_TESTHOST_SHUTDOWN_TIMEOUT=120000` set.

## Test organization and consolidation

Tests live under production-area folders in `GitWizardTests/`. Each fixture has a unique simple class name and one matching `<ClassName>.cs` file. Large fixture families split into independent concern-named classes with a one-line rationale. Shared helpers live in `TestSupport`; file moves preserve namespace-scoped setup. See [test organization](test-organization.md) for the area/partial map, layout check, and before/after per-file coverage procedure. `AgentInstructionsTests` verifies that test classes named here exist. Cite test classes and members by name, without source line numbers.

Place behavioral tests beside the fixture for their production subject. Use
table-driven cases for inputs with the same setup and assertions. Test filenames
describe the subject and exclude `CoverageBoost`, `CoverageSafetyBoost`,
`Additional`, `More`, and `SmallFiles`.

Before deleting a repeated test, record its surviving test/case and compare
covered production line sets by assembly and file before and after the subject
batch, using the same host, build configuration, filter, and
`GitWizardTests/coverlet.runsettings`. Preserve the TRX and Cobertura results
outside the checkout. A passing 90% aggregate gate alone does not prove that a
specific covered line or assertion survived.

Filename check (PowerShell, repository root):

    $bad = Get-ChildItem GitWizardTests -Recurse -File -Filter *.cs |
        Where-Object { $_.Name -match 'CoverageBoost|CoverageSafetyBoost|Additional|More|SmallFiles' }
    if ($bad) { throw ($bad.FullName -join [Environment]::NewLine) }

Expected: no output and successful exit.

## Shared test support (`GitWizardTests/TestSupport/`)

Central test scaffolding lives in `GitWizardTests/TestSupport/` (`TempDirectory`, `LocalFilesSandbox`,
`RecordingUpdateHandler`, `QueuedUiDispatcher`, `ThreadedUiDispatcher`, `TestViewModels`,
`ScriptedVolumeChangeSource`, `FakeFanotifyNative`, `RootStatuses`, `TestTimeouts`,
`FixedTime`, `CancellationWaits`);
the main doubles and fixtures are inventoried below.

- `TempDirectory`: Owned temporary directory fixture providing disposable isolated filesystem trees and directory cleanup (`Path.GetTempPath()` is restricted to this fixture). Every instance lives under one unique per-process run root (`gw-run-*`) directly in the system temp folder. On Linux and macOS, `PhysicalTempPathInitializer` first points the test process's `TMPDIR` at the folder with every symbolic link resolved, because the product reports resolved paths and the macOS temp folder sits behind the `/var` link. `Dispose` retries a failed delete, then reports the path and exception to `TestContext.Progress` (visible in TRX logs and `dotnet test --verbosity normal`; default console verbosity hides progress output for passing tests). `GlobalTestSetup` retries cleanup of the root and any remaining fixtures when the assembly finishes. An interrupted run leaves its root behind until a later run sweeps it (see `TestRunOwnership`).
- `LocalFilesSandbox`: Disposable test sandbox for `GITWIZARD_HOME` redirects, restoring prior environment state and clearing static caches on disposal. Disposal closes the log writer before deleting the home (`GitWizardHome-*`, under the run root), because an open log file blocks the delete on Windows. When the assembly finishes, `GlobalTestSetup` fails the run if any sandbox home is still there: a sandbox was not disposed, or its delete failed. A run that is killed or cancelled never reaches teardown, so its run root stays behind with whatever it held until a later run sweeps it.
- `ExecutableSearchPathOverride`: Replaces `PATH` until disposed, so on Linux and macOS a test of an elevation route cannot start the real `sudo`.
- `TestRunOwnership`: Writes an owner record beside each run root and per-run home (`<directory>.owner`: machine, Linux process-id namespace, process id, process start). When a run starts, `GlobalTestSetup` deletes the run roots in the temp folder and the per-run homes beside its own whose recorded process is provably gone. A directory without a readable record is never touched, however old it is.
- `RecordingUpdateHandler`: Unified concurrent recording `IUpdateHandler` double with snapshot array properties and optional invocation hooks (`StartingProgress`, `ReportingDiscovery`, `CreatingRepository`, `CompletingRefresh`, etc.).
- `QueuedUiDispatcher`: Synchronous or queued `IUiDispatcher` supporting manual draining, stepping, and off-UI-thread simulation without background threads.
- `ThreadedUiDispatcher`: Dedicated-thread FIFO `IUiDispatcher` pumping callbacks for realistic UI-thread affinity and debounce assertions.
- `TestViewModels`: Centralized factory methods for `MainViewModel` and `SettingsViewModel` with defaults to prevent scattered stub construction. Created view models report Live as available on every host; a test of another capability sets `LiveWatch.CapabilityProbe`, and a test that constructs a window assigns `TestViewModels.LiveAvailable` to it.
- `SimulatedWatchPlatform`: Declares an elevated Windows host to the CLI watch command, so fixtures that drive `--watch` through fake sources pass its platform gate on every host and never reach the sudo relaunch. Fixtures using it are `[NonParallelizable]` and call `Reset` in teardown.
- `ScriptedVolumeChangeSource`: Unified `IVolumeChangeSource` and `IVolumeScanProgress` double for scripted batch delivery, arm gates, failure simulation, and late subscriber death replay.
- `FakeFanotifyNative` / `FanotifyMarkCall`: Rich in-memory Linux fanotify native mock supporting initialization, descriptor maps, directory opening, marks, read/poll, and handle resolution.
- `RootStatuses`: Consistent factory for synthetic `RootStatus` instances with independent `watchSupported` policy.
- `TestTimeouts`: Canonical timeouts exposed as get-only properties (`HangGuard` at 10s, `BrokerHangGuard` at 30s, `ShortHangGuard` at 5s). `ShortHangGuard` is used as scenario data where a production constructor reads its timeout from an injected `FakeTimeProvider` (`HangGuard` and `BrokerHangGuard` remain defined alongside it).
- `FixedTime`: Fixed `DateTime` and `DateTimeOffset` values for timestamps a test only records.
- `CancellationWaits`: `UntilCancelledAsync(token)`, the timer-free park for a double that never finishes on its own.
- `RefreshOverlapProbe`: Records the thread and concurrency of each nested refresh's phase 0, so a test asserts nested refreshes ran inline on the outer refresh's worker.
- `TimerSignalingClock` / `PacedVolumeChangeSource`: A `FakeTimeProvider` that reports each timer it creates, and a volume source whose batches the test writes one at a time; together they drive `RepositoryWatchService` debounce windows without real time.
- `WatchSignals`: Re-evaluates awaited conditions on the events an `IndexVolumeChangeSource` and its `FileIndex` instances already raise (readiness, capacity and journal warnings, drive failure, source death, watch state, changes), so a watch test waits for the production callback; a test fake calls `Notify` for state it changes itself.
- `ChildProcessWaits`: Untimed `WaitForExit` for a real child process; cancelling the test's token kills the process tree.
- `ControlledDelayClock`: A `TimeProvider` that exposes the timer it creates, so a test advances a delay by hand instead of waiting for it.
- `FrozenCacheClock`: A `TimeProvider` whose `GetUtcNow` is one fixed instant, for cache-age assertions.
- `RecordedTimestampClock`: A `TimeProvider` constructed with timestamps in seconds whose successive `GetTimestamp` reads return the corresponding ticks, for elapsed-time assertions.
- `StubUiDispatcher` / `ReentrantUiDispatcher`: Synchronous `IUiDispatcher` doubles; the stub runs every action inline as the UI thread, and the reentrant one runs one continuation as soon as a condition becomes true inside a dispatch.
- `StubUserDialogs` / `StubClipboardService` / `StubFolderPicker`: Recording doubles for the desktop dialog, clipboard and folder-picker interfaces, with scripted results.
- `TempRepoFixture`: A throwaway libgit2 repository in a temp directory, for pending-change and unpushed-commit state, with `Copy()` for per-class template reuse.
- `GitScenarioRepo`: A throwaway repository driven through the git CLI for merge-detection and prune scenarios (squash and rebase merges, stashes, worktrees, a bare origin).
- `JournalSettingsFixture` / `LiveWatchControllerFixture` / `MainViewModelLiveEventFixture` / `ProgramWatchStartupFixture` / `ElevatedHelperSourceFixture` / `IndexVolumeChangeSourceCompletionFixture` / `UpstreamDiagnosticsFixture`: Abstract base classes holding the setup, teardown, helpers and doubles of one test family, so its independent fixtures share them.
- `PackedIndexFixture` / `IndexOwnerFixture` / `IndexCacheFixture`: Synthetic packed MFT index blocks, an index owner built over them, and an on-disk index cache directory, so index-backed tests need no real volume.

### Scaffolding regression checks

Regression checks for test scaffolding:

```bash
# Direct temp path allocation is forbidden outside TestSupport
grep -rn 'Path.GetTempPath()' GitWizardTests

# Update handlers must be consolidated in TestSupport
grep -rnE 'class .*: IUpdateHandler' GitWizardTests

# No local static hang-guard fields: per-site hang guards are deleted, the test host owns the bound
grep -rn 'static readonly TimeSpan HangGuard' GitWizardTests

# Find inline 5s/10s/30s literals for hang-guard review; exclude canonical definitions
grep -rnF --include='*.cs' --exclude=TestTimeouts.cs -e 'TimeSpan.FromSeconds(5)' -e 'TimeSpan.FromSeconds(10)' -e 'TimeSpan.FromSeconds(30)' GitWizardTests
```

Expected: only `TestSupport/TempDirectory.cs` matches for temp path, only `TestSupport/RecordingUpdateHandler.cs` matches for `IUpdateHandler`, and zero matches for `static readonly TimeSpan HangGuard`.

Expected for the inline-literal grep: zero matches (no 5s/10s/30s data sites remain).
Review any future matches to distinguish hang guards from test data; intervals,
debounces, asserted values, manual clock advances, ages and timestamps stay literal.
Guards with other values stay unchanged when no same-value `TestTimeouts` member exists.

## Debugging

- `dotnet-dump collect -p <pid>` - capture a dump of a hung/crashed process
- `dotnet-dump analyze <dump>` - inspect threads, stacks, exceptions (`pe` for last exception, `clrstack` for managed stacks)
- `dotnet-stack report -p <pid>` - quick stack trace of all threads without killing the process

Use these to debug crashes/freezes instead of guessing. For the GUI app, run the exe in the background, get its PID, and collect a dump if it hangs.

## Manual testing

Attended verification steps that cannot run on CI (real elevation prompts, a real desktop
session) live in [the manual test plan](manual-test-plan.md). Run its
**CLI live smoke** pass first on any attended re-test, before GitWizardUI testing -
`scripts/cli-live-smoke.ps1` drives it end to end and prints PASS/FAIL per step.

## Screenshots

### Local

Run `scripts/update-screenshots.ps1` (any shell with PowerShell; no display, elevation or WinAppDriver needed). It builds and runs `GitWizardUI.Screenshot` (headless Avalonia, in `git-wizard.slnx`) against a synthetic three-repository fixture (`GITWIZARD_HOME` redirected under `artifacts/`, `GITWIZARD_NO_MFT=1` so no UAC broker launches) under a hard timeout, and writes `Screenshots/GitWizardUI.png`; `-OutputPath <file>` writes elsewhere. Agents that need to "see" the UI run it and read the image. Never run the tool against this machine's real repositories: a live refresh of hundreds of them never settles within the capture window.

The `test-windows` job in `ci.yml` runs the script to `artifacts/GitWizardUI-ci.png` and uploads the `GitWizardUI-screenshot` artifact on eligible `main` pushes (skipping report-only and verified-tree-reused runs), enabled nightly (`schedule`) runs, and manual `workflow_dispatch` runs - not on pull requests or merge-train pushes. The accepted trade-off is that a broken capture is caught after merge, or on the next enabled nightly when a `main` push reuses a verified tree. The CI capture calls the fixture wrapper, a 10-minute step deadline also covers build/setup, and a missing screenshot artifact fails the upload step. Manually run development tools are kept and exercised in CI, never deleted for lacking a CI caller; `ci/test_parse_jb_report.py` and `ci/test_verify_windows.py` do this for `ci/parse-jb-report.py` and `scripts/verify-windows.sh` in the contracts gate.

#### Scripted interaction frames

Pass `-StepsPath steps.json` to the wrapper (or `--steps steps.json` after the
optional output path when running the capture tool directly). The file is an
ordered JSON array, for example:

```json
[
  { "action": "setText", "watermark": "Search repositories...", "text": "beta" },
  { "action": "capture", "name": "search-beta" },
  { "action": "setText", "watermark": "Search repositories...", "text": "" },
  { "action": "click", "name": "SortByRecentlyUsed" },
  { "action": "click", "name": "GroupByDrive" },
  { "action": "capture", "name": "group-drive-sort-recent" }
]
```

```powershell
pwsh -NoProfile -File scripts/update-screenshots.ps1 -OutputPath artifacts/frame.png -StepsPath steps.json
```

`setText` selects a TextBox by exactly one of `name` or `watermark`, and requires
`text` (empty clears it). `click` selects a Button by `name` and invokes its normal
click path, including enabled command bindings. `capture` writes
`<output-stem>-<name>.png` beside the initial frame. Capture names contain only
ASCII letters, digits, hyphens and underscores. Properties and action values are
case-sensitive; unknown properties, invalid steps, and missing or ambiguous
controls fail with a diagnostic and a nonzero exit code.

The initial frame is always captured before any steps. With no steps file, the
tool writes only the original frame as before. Each interaction uses the same
fixed 15 dispatcher-pump/100 ms pause cycles as the trial to allow queued bindings,
search debounce and rendering to settle; captures pump once more before rendering.
This is a bounded synthetic interaction sequence, not a wait-for-background-work
protocol or a substitute for headed layout checks. `ScreenshotStepsTests` uses the
existing headless NUnit setup and a dispatcher drain without real sleeps.

### CI (recommended for release prep)

Trigger `.gitea/workflows/ci.yml` manually from the Actions tab or the
repository's workflow-dispatch REST endpoint, using the configured forge and bot identity.

The `test-windows` job must be enabled (`WINDOWS_CI` is not `off`). Capture runs after the earlier steps in that job, including the tests and coverage gate, succeed. The job uses the fixture wrapper with a 10-minute step deadline and uploads `GitWizardUI-ci.png` in the `GitWizardUI-screenshot` artifact (failing if missing). Download the artifact and commit the image to `Screenshots/GitWizardUI.png`.

## Verification sources

The build recipe is `ci/gates.sh` and `ci/windows-gates.ps1`; the reference paths and
pre-build guards are in `Directory.Build.targets`. NUnit setup is in
`GitWizardTests/TestSupport/GlobalTestSetup.cs` and `GitWizardTests/coverlet.runsettings`.
Stress workers and iterations are in `GitWizardTests/UI/LiveWatchControllerTests.cs`.
Screenshot isolation and capture are in `scripts/update-screenshots.ps1` and
`GitWizardUI.Screenshot/Program.cs`. CI upload names and conditions are in
`.gitea/workflows/ci.yml`.

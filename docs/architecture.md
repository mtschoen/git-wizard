# Architecture

This page retains the discovery and desktop narrative from AGENTS.md. See
[watch and recovery](watch-and-recovery.md), [testing](testing.md) and
[CI and release](ci-and-release.md) for their areas. Library-owned behavior is
defined in MFTLib's [architecture](../external/MFTLib/docs/architecture.md),
[block ownership](../external/MFTLib/docs/block-ownership.md),
[broker lifetime](../external/MFTLib/docs/broker-lifetime.md),
[query lifetime](../external/MFTLib/docs/query-lifetime.md),
[checkpoint loss](../external/MFTLib/docs/checkpoint-loss.md) and
[watch lifetime](../external/MFTLib/docs/watch-lifetime.md), not duplicated here.

## Discovery and cache integration

The default CLI report prints human-readable attention details and run diagnostics; only `--json` reserves stdout for strict JSON. Progress and verbose debug diagnostics use stderr during report execution; the desktop view model owns the remaining command queue.

- **MFTLib** - `MftIndexSession` owns one `FileIndex` per requested directory root, a borrowed `FileIndexSet` for queries, and its lazy broker session. Every name is stored. MFTLib selects the producer under `Automatic`; `--no-mft` selects `WalkOnly`. Directory-view queries are implicitly scoped by the library. Discovery queries `.git` and `HEAD`, applies candidate admission to resolved index paths, and validates repository structure. The report can transfer its prepared owner to Live without another open. See [directory-root integration](directory-root-integration.md) for options, aliases and watch identity.

- **Discovery scope and persistent cache policy** - `MftIndexCachePolicy` owns `GetLocalFilesPath()/mft-index/blocks` and the `GWMI` version-3 tag. MFTLib separately validates scan shape, including freed-record inclusion and walk pruning. A cache-only tag/shape mismatch is `CacheIdentityMismatch`, and an unusable cache directory is `CacheDirectoryUnusable`; discovery rescans when its purpose requires current inventory, into a private block while the directory stays unusable. Blocks are never migrated. MFT metadata includes all records and names on the volume, potentially including other users' paths. Candidate policy does not limit that metadata. Walks additionally prune subtrees. A process running as the user can read the mapped/backing blocks; cache protection and ownership follow MFTLib's contracts.

  - **Cache modes.** Sessions accept `Persistent`, `ExistingOnly`, and `Disabled`. Windows Automatic discovery and watch preparation start cache-only, then rescan roots whose purpose requires it. Explicit `WalkOnly` discovery is uncached. `CaptureRootStatuses()` retains per-root failures, and unsuccessful discovery freezes those statuses. Failures do not prove an empty inventory. Cache-mode, snapshot-age and housekeeping semantics follow the linked MFTLib contracts.

  - **Ownership.** `MftIndexSession.IsFaulted` reads `BrokerSession.Ended.IsCompleted`. Disposal stops and disposes the index before disposing the session, then the `MftIndexDiagnostics` relay drains. The relay feeds `FileIndexOptions.Diagnostics` into `GitWizardLog` at Info level from a worker; the library callback only enqueues (256 records, oldest dropped, drop count logged on drain). Broker process/channel lifetime is MFTLib's contract, linked above.

- **Marker matching** - `SelectGitEntries` adopts case-insensitive exact-name matching, including `.GIT`. Do not add an ordinal post-filter. Index paths retain their resolved spelling; configured admission policy is projected onto those paths without an independent alias resolver. Keep filesystem validation at the Windows boundary; tests use owned trees and synthetic volume facts.

- **Discovery ownership** - Exactly one consumer owns the transferable `MftIndexSession` at a time: discovery result -> report -> view model -> `IndexVolumeChangeSource` -> disposal. `FileIndexSet` is borrowed query access, not a second resource owner. Detach/take operations clear the previous holder; replacing an owner disposes the previous one. Untransferred discovery results and reports dispose their retained owner. `DiscoveryIndex` and its owner are never serialized; report schema remains **2.1** and Git metadata remains owned and reported by the existing Git repository layer. This port changes repository discovery, not Git reporting. Stopping Live detaches handlers and stops the pump before disposing the session, which disposes the index before its broker connection. Restart creates a new source and follows the same single-owner rule; a disposed, faulted, or drive-mismatched prepared owner is disposed and replaced, never reused.
- **Root selection** - `RootKeyProjection.ParseRootKeys` parses directory paths and volume specifications. Prepared ownership compares those exact keys. Discovery may borrow a prepared superset; watch requires the exact requested root set. Volume reporting uses library observations rather than configured path letters.

- **Discovery index residency** - Repository sizing runs in the background alongside refresh. Repository and ancestor-owner maps use `IndexRecordKey`, including its captured sequence number, so a deleted directory's replacement cannot inherit the old repository's byte total. After finishing each index, including skipped or failed sizing, it calls `FileIndex.ReleaseResidentPages` so mapped pages do not accumulate across volumes while the session remains prepared for Live. This is advisory page release, not index disposal; ownership, query results and longest-first refresh scheduling are unchanged. Later index reads may fault pages back into the working set.

- **Elevation integration** - WindowsDefender calls `ElevationUtilities.TryAddDefenderProcessExclusions`; tests supply a fake `IElevationProvider`. MFT discovery uses the journal broker, including when the caller is already elevated. The elevation API contract is in MFTLib's [elevation documentation](../external/MFTLib/docs/elevation.md).

- **Windows Defender setup:** On Windows, Configure Windows Defender adds process-name exclusions for `dotnet.exe`, `git.exe`, `git-lfs.exe`, `git-wizard.exe`, and `GitWizardUI.exe`. The desktop executable also hosts its elevated MFT broker. `WindowsDefender.IsActive()` gates the desktop button (hidden until an off-UI-thread probe confirms availability, and re-checked on click), CLI `--setup-defender` (refuses with stderr explanation and exit 1 before session startup or elevation), and the `--elevated-defender` child (`WindowsDefender.AddExclusions`) by querying `Get-MpComputerStatus` and failing closed unless `AMRunningMode` is `"Normal"` and `AntivirusEnabled` is `true`. The result and process list appear in the setup alert and the in-memory Errors window; this window includes successful Defender setup diagnostics as well as errors. These exclusions reduce protection for files opened by any executable with a matching name, regardless of location; they do not exclude the executable file itself or guarantee that every Defender capability is bypassed. No MFT cache-path, temporary-directory, or volume exclusion is added.

- **Self-elevation** - Both CLI and GitWizardUI dispatch MFTLib's elevated `--broker` child mode via `ElevatedEntryPoint.RunBrokerIfRequested` (for broker-backed MFT discovery, `--watch`, and the UI's Live mode), plus the `--elevated-defender` hidden arg for Defender exclusions, before any normal/Avalonia startup. GitWizardUI also dispatches `--linux-watch-helper` (`LinuxWatchHelperHost.TryRun`), the windowless root helper that an unelevated desktop starts through pkexec for Linux Live; the CLI never uses it and elevates `--watch` by relaunching itself through sudo.
  The [desktop helper design approved on 2026-11-19](https://gitea.fleet.sticktoitive.net/schoen/git-wizard/issues/617#issuecomment-179473) records the JSON-lines protocol and pipe lifetime. The [packaging decision](https://gitea.fleet.sticktoitive.net/schoen/git-wizard/issues/617#issuecomment-179509) accepts native library extraction by the published Linux executable.

### Local-file commands

Local-file maintenance commands separate report/list clearing, MFT index block clearing, and full local-file deletion across the CLI and desktop UI.

- `ClearCache` and `--clear-cache` delete only `repositories.txt` and `report.json`; configuration and index blocks remain.
- `MftIndexCacheMaintenance.Clear(GetLocalFilesPath())` backs CLI `--clear-index-cache` and the sidebar Clear Index Cache action.
- It calls `CacheDirectory.DeleteCached` for the current `blocks` directory, then `InspectCached` for a fresh inventory.
- Unknown layouts are preserved, and busy or failed blocks can be retried by a later run.
- Deletion leaves lock files and directories in place. `MftIndexCacheMaintenance` never deletes files itself, releases an active owner, or opens a broker.
- Per-block failures continue, directory/inspection errors are reported, and busy drives remain while unlocked drives clear.
- The CLI exits 0 on success, 1 on incomplete maintenance, and does not proceed into discovery/report generation.
- `IndexCacheViewModel` owns index-cache `RefreshAsync` (inspect, rendered by `MftIndexCacheStatusFormatter`, the same text as `--index-cache-status`) and `ClearAsync` (index blocks only) behind one busy guard for both the sidebar and the status window; its work runs off-thread and posts result/busy properties through `IUiDispatcher`.
- `IndexCacheViewModel` also owns `ClearCacheAsync` (disposes the prepared discovery index session in `PreparedDiscoveryIndexStore`, deletes `repositories.txt` and `report.json`, and alerts `"Cache Cleared"`) and `DeleteAllLocalFilesAsync` (disposes the prepared discovery index session, calls `LocalFiles.TryDeleteAllLocalFiles`, and alerts `"Files Deleted"` or `"Files Not Deleted"`).
- Inspection is point-in-time, not a permission to delete.
- Locks and directories remain, so Delete All Local Files continues to refuse while `mft-index` exists.
- `TryDeleteAllLocalFiles` (CLI `--delete-all-local-files`, UI Delete All Local Files) refuses while the `mft-index` subtree exists, including an empty subtree, before deleting anything; the CLI exits 1 with the reason on stderr and the UI shows `"Files Not Deleted"`.
- Do not manually remove lock files while indexes are in use.

### Index cache status and inventory

`MftIndexCacheInspection` inspects the Windows MFT index cache directory and combines it with active session snapshots without transferring ownership.

- `MftIndexCacheInspection` inspects the cache directory (`MftIndexCachePolicy.GetCacheDirectory(localFilesPath)`).
- Non-Windows platforms report that MFT index cache is not applicable and bypass inspection calls without cache initialization.
- On Windows, an explicit directory preflight (`File.GetAttributes`) verifies the directory exists and is a directory (throwing an error for non-directories and returning empty inventory for missing paths) before calling `CacheDirectory.InspectCached`.
- The snapshot carries the requested `MftIndexCachePolicy.CacheTag` (`RequestedCacheTag`) and each inventory row prints the block's stored `CachedBlockStatus.CacheTag` beside it (`unavailable` when the block could not be inspected).
- Active session backing is captured via `MftIndexSession.CaptureCacheStatus()` and `IndexVolumeChangeSource.CaptureCacheStatus()`, returning immutable `MftActiveCacheSession` snapshots carrying volume identities and `RootStatus` under existing disposal gates without transferring ownership.
- Refresh rereads in-memory statuses, including after `RescanAsync`.
- Status observations are point-in-time, holder identity is unavailable for held slots, and directory-entry last-write time is labeled as such rather than as scan or catch-up time.
- Report schema remains 2.1, and backing labels follow MFTLib's block-ownership contract.

## Desktop

`DuplicateNames` and `Largest` are inapplicable to repository discovery: discovery
does not group arbitrary duplicate names or rank file sizes. `HEAD` markers supply
bare-repository candidates through `SelectBareCandidates`; ordinary and gitfile
repositories are selected from `.git` markers. Directory walking uses the same
all-name index format and candidate selection, with GitWizard's walk pruning policy.

- **Desktop single instance:** `GitWizardUI.Program.Run` dispatches the MFTLib
  broker, Defender and Linux watch helper child modes before evaluating the mutex name or touching
  Avalonia. `DesktopInstance` uses a stable named mutex scoped to the current OS
  user across sessions; Windows names include the user's SID. Ownership is taken
  with `WaitOne(0)` and held synchronously through the desktop lifetime, released
  in `finally` on the same thread. Abandonment transfers admission ownership.
  A duplicate reports `git-wizard is already running`, shows a native Windows
  notice where applicable, and returns 1 without starting the application.
  Do not move this rule into MFTLib, the CLI, App initialization, or the screenshot
  executable. It does not describe canonical-versus-private MFT backing and must
  not change the library's private fallback. Startup tests use unique mutex names
  and distinct threads because same-thread mutex waits are recursive.

- **Desktop view-model composition:** `MainViewModel` (`GitWizardUI/ViewModels/MainViewModel.cs`) is a sealed composition shell with no partial files. It constructs and exposes `StatusHeader` (`StatusHeaderViewModel`), `PreparedDiscoveryIndex` (`PreparedDiscoveryIndexStore`), `RepositoryList` (`RepositoryListViewModel`), `Refresh` (`RefreshCoordinator`), `LiveWatch` (`LiveWatchViewModel`), `Commands` (`RepositoryCommandsViewModel`), `IndexCache` (lazily created `IndexCacheViewModel`), and `ErrorLog` (`ErrorLogViewModel`), plus `ErrorsButtonLabel`, the shell Defender diagnostic helper `LogError`, and `DisposeAsync`. No child component holds a reference back to `MainViewModel`. `MainWindow.axaml` uses compiled bindings (`x:DataType="vm:MainViewModel"`) targeting the owning component properties (`StatusHeader.HeaderText`, `RepositoryList.*`, `Refresh.*`, `LiveWatch.*`), while row templates bind to `vm:RepositoryNodeViewModel`.
- **IUpdateHandler** - Interface for progress reporting, used by both CLI (UpdateHandler) and GitWizardUI (RefreshCoordinator).
- **Discovery walk progress** - A discovery that walks directories (every non-Windows discovery, and Windows with `--no-mft`) announces itself with `IUpdateHandler.StartDiscoveryWalk` and subscribes `DiscoveryScanProgress` to MFTLib's `FileIndexOptions.ScanProgress`. The sink sums the per-directory samples over all roots into `ReportDiscoveryProgress` calls on the walking thread, and detaches when discovery ends, fails or is cancelled, because a retained index keeps its options. An MFT discovery uses `StartProgress` and takes no scan samples; a root that falls back from the MFT to a walk reports only its completion.
- **Refresh status on the desktop** - `IsScanning` ("Scanning for repositories") stays set through a discovery walk, while the progress panel below the list shows an indeterminate bar and the entries and directories read so far with the latest directory. The finished walk keeps its line until the "Scanning repositories" count replaces it. Neither changes when repositories appear: rows still arrive after discovery returns.
- **Repository projection and rows** - `MainViewModel.RepositoryList` owns repository node collections, row materialization and replacement, cached-report pre-population, UI path pruning, visible rows, selection, filter/group/sort modes and search debounce. Row addition, batch addition and completion updates take an explicit `streaming` argument from their refresh or Live caller. `MainViewModel.Refresh` (`RefreshCoordinator`) owns refresh state and clears `IsScanning` when its UI command drain applies repository arrivals. `RepositoryListViewModel.ApplyFilterAndGrouping()` builds a new `ObservableCollection` off-screen and swaps it on the UI dispatcher with the view's scroll/selection hooks. `StatusHeaderViewModel` receives the visible-row counts after the swap.
- **UI command queue** - `RefreshCoordinator` owns the UI command queue. Background refresh threads enqueue `RepositoryUICommand` structs; the first enqueue of a burst starts one 250 ms batching window on the injected `TimeProvider`, and its expiry posts one drain to the UI dispatcher that applies the whole batch and the latest progress, including the latest discovery walk sample; `MainViewModel.DisposeAsync` calls `Refresh.StopUIDrain()` before stopping Live.
- **My Repositories filter** - `RefreshCoordinator` reads the global git email via `GitWizardConfiguration.ReadGlobalUserEmailAsync` (`GitCli`) on the first refresh and stores it on its `RepositoryListViewModel`.
- **RefreshStatus enum** - Per-repo status (Refreshing/Success/Timeout/Error/SubmoduleIssue) drives the status icon in column 0. `MarkRefreshFailed()` on `GitWizardRepository` handles timeout/error paths.
- **Header and prepared-session composition** - `MainViewModel` exposes `StatusHeader` (`StatusHeaderViewModel`, which owns `HeaderText`, the refresh-summary baseline, and filter/group suffix recomposition) and `PreparedDiscoveryIndex` (`PreparedDiscoveryIndexStore`, which owns the single prepared `MftIndexSession` between discovery and Live watch startup, disposing any prior owner on replacement).
- **Live composition** - `MainViewModel.LiveWatch` (`LiveWatchViewModel`) owns the Live controller, capability and toggle state, repository events, startup inventory application, readiness/history, scan progress, journal warnings/actions and capacity warnings with their rescan action. It observes `RefreshCoordinator.IsRefreshing` directly and passes that current value to repository row operations. Settings shares its journal-warning and capacity-warning collections; the lazily created Index Cache Status view model wraps its existing volume and event collections. Shell disposal stops the refresh drain, disposes Live on its required dispatcher boundaries, disposes the prepared index, then disposes the repository list's search debouncer.

## Discovery coordinator

- **Discovery coordinator** - Every entry point uses `RepositoryDiscoveryCoordinator`. `DiscoveryScope` expands search and retained roots; MFTLib classifies them and chooses the producer. `PathAdmission` is the one function that decides whether a path may be listed, probed or opened. Search and retained roots, indexed selection, replay, Linux retained roots, Live, the saved list, the cached report, `--paths`, `check`, and worktree, submodule and module-directory expansion all call it with the spelling they received, before trimming or normalizing. `PathAdmissionContext` names the route and `PathAdmissionScope` carries the configured roots and exclusions; the checks are private to `PathAdmission`. Ignored ancestors reject descendants, hidden settings apply between search root and candidate, temporary paths require opt-in or an explicit temporary search root, nothing inside `.git` is a candidate, and on Windows a folder name ending in a period or a space is refused. `Evaluate` returns a refusal for a route to skip and logs an unsupported name once; `Require` throws for a path the user typed. Walk options prune `.git` in every casing, configured hidden/ignored paths and concrete temporary paths. An exhausted walk block or access-denied subtrees make inventory incomplete. Root identity, options injection and observed watch-volume mapping are documented in [directory-root integration](directory-root-integration.md).

  - **Source selection.** Ordinary discovery reuses `repositories.txt` when allowed. On a miss, Automatic opens cache-only without UAC and rescans roots that need current inventory; producer eligibility determines whether that scan uses MFT or walking. The all-clone inventory commands (`branches`, `tags`, `remotes`, `contains` and `prune`, `DiscoveryPurpose.Current`) catch up warm-started cached indexes from the USN journal and rescan roots that cannot catch up (lost checkpoint, exhausted block, non-watchable cached walk, or failed catch-up), while ordinary reports retain their list/snapshot cache behavior and `--sweep` keeps `Rebuild`. Rebuild always requires a current scan. Machine-wide sweeps require current discovery and can emit partial JSON with exit **5**; explicit-path sweeps inspect only their supplied repositories. Bare repositories use `HEAD` plus `objects`/`refs` structure. Replay applies the same ignored/hidden/temp policy as indexed selection.

  - **Watch startup.** `PrepareWatchAsync` (CLI `--watch` and desktop Live start/respawn) arms the platform source first, reconciles membership against the exact watched session (including retained roots outside the search roots' drives), buffers journal changes during arming, and returns a `WatchStartupResult`: inventory, arm result, source, watch volumes, and the buffered batches. `RepositoryWatchService` delivers the buffered batches through its normal ordered event path once filters are built, so changes made during catch-up are not dropped. A null source means nothing to watch: complete-empty (report and stop) or unusable (surface errors, no respawn). Linux arms fanotify marks over search plus retained roots before one recursive discovery pass per start, then consumes queued events; no MFT cache on Linux. An unelevated desktop arms them through the pkexec helper, so the prompt is raised by the arm, after scope expansion; a startup whose roots are all relative or provably missing raises no prompt.

### Discovery outcomes and publication

Every discovery reports one of four outcomes that govern list publication, report writing, and CLI exit codes.

- Every discovery reports `CompleteEmpty`, `CompleteNonempty`, `Partial`, or `Unusable` (`DiscoveryInventory`, with per-root `RootObservation`s, per-drive errors, and drive statuses).
- Only complete outcomes publish a full inventory (`CanPublishFullInventory`): complete-empty clears `repositories.txt` and publishes an empty report; unusable preserves the previous list and published report with no automatic crawl or second elevation attempt.
- Partial discovery reconciles an existing nonempty list only when at least one root was completely observed, retaining failed or unobserved scope.
- Otherwise partial paths are usable for the current run without updating `repositories.txt`.
- A partial zero-result is never globally empty.
- An ordinary report whose discovery cannot publish exits **3** (`GetDiscoveryExitCode`); explicit `--paths` runs are unaffected.
- The read-only inventory verbs (`--sweep`, `tags`, `branches`, `remotes`, `contains`, dry-run `prune`) scan a partial discovery's repositories, mark the report with `Discovery` (`PartialDiscoverySummary`) and exit **5** if the report is written successfully.
- `--scan-only` prints the discovered paths and exits **5**.
- Machine-wide `prune --apply` still exits **3** on partial discovery; an unusable discovery exits **3** for the inventory verbs and **1** for `--scan-only`.
- Report schema stays **2.1**.

## Local files

GitWizard stores config and cache in `~/.GitWizard/` (overridable by `GITWIZARD_HOME`):
- `config.json` - Search paths, ignored paths, `includeTempDirectories` (temp directories -
  every profile's `AppData\Local\Temp` on Windows, the process's %TEMP%/%TMP%, and `/tmp` plus
  `$TMPDIR` on Linux - are excluded from discovery and Live by default; set true to include
  them), `skipHiddenDirectories` (directories whose name starts with `.`, or on Windows carries the Hidden attribute, are
  included in discovery and Live by default; set true to skip them).
  `ignoredJournalWarnings` stores full 64-bit volume serials for dismissed journal
  warnings.
- `repositories.txt` - Cached repo list
- `report.json` - Cached report
- `mft-index/blocks` - Persistent all-name index metadata (Windows), versioned by the
  `GWMI` cache tag; not a repository list. Cleared explicitly via `--clear-index-cache`
  or sidebar Clear Index Cache (locks and directories remain). Delete All Local Files refuses while
  it exists, and Clear Cache leaves it alone

## Tips

- `git update-index --refresh` is expensive, so it runs only when `deepRefresh` (`GitWizardReportOptions.DeepRefresh`) is true and is skipped otherwise. The desktop sets it for refreshes that fetch remotes and for the per-repo deep refresh button; the CLI never sets it, with or without `--fetch`.
- A fetching refresh runs `git fetch --all --no-recurse-submodules` in the checkout, then each initialized submodule and linked worktree fetches through its own refresh, so a failure lands on the entry it belongs to. One `FetchSession` per run fetches each common git directory once: checkouts that share refs share the outcome, and parallel refreshes cannot collide on ref locks. A failed fetch stays on the entry until a later fetch succeeds (`HasStatusError` separates it from a refresh that could not read the repository).
- `git-wizard check <path>` (`ReadinessCheck`) is one fetching refresh of one checkout, judged by the same fields as `IsPublishReady` and worded per failing part; a part that could not be checked is `unknown`, and nothing is saved.
- Pending changes use read-only
  `git --no-optional-locks status --porcelain=v2 -z --untracked-files=all --ignore-submodules=all`
  at or above 70,000 tracked index entries (`TrackedFileThreshold`), or when the repository's
  previous status check exceeded 1.0 second (`StatusTimeThresholdSeconds`), or while
   `UseCliStatus` remains set from an earlier slow status check; otherwise they use LibGit2Sharp.
   Split indexes also use CLI status. One `git ls-files --stage -z` result supplies
   split-index gitlinks to submodule refresh, health and pending-change counts.
  Both paths record `StatusTimeSeconds` in `report.json`, and `UseCliStatus` keeps small
  repositories that become fast under the CLI from flipping back to LibGit2Sharp on the next
  refresh. Both paths exclude submodule working trees and restore staged
  gitlink changes through direct HEAD/index lookups at declared submodule paths. Removed
  gitlinks do not count an initialized child's untracked directory placeholder separately.
   Child refresh results supply submodule working-tree changes, filtered by each submodule's
   ignore value resolved in process with Git's precedence (`submodule.<name>.ignore` in the
   repository configuration, then in `.gitmodules`, then `diff.ignoreSubmodules`): `all` counts
   neither the child's changes nor a checkout that differs from the gitlink, `dirty` counts only
   the differing checkout, `untracked` also counts the child's tracked changes, `none` counts
   all. The configuration is read once per parent refresh and only when a submodule is a
   candidate. CLI failures on ordinary
   indexes fall back to LibGit2Sharp with one warning per repository object, recording the
   fallback status time and clearing `UseCliStatus`. Split-index failures report a refresh
   error. Counts sum the staged and worktree
  groups independently, so one path
  can contribute twice; conflicts and type changes are dirty but contribute zero.
  Git's `status.renames` configuration governs CLI rename detection. Deep refresh still
   refreshes the index first. When LibGit2Sharp rejects a split index, clone inventory
   checks declared, indexed and HEAD gitlink paths for initialized checkouts. The sweep
   uses Git status for dirty files when the working tree has a `.gitmodules` file and
   `submodule.<name>.ignore` is declared there or in the repository configuration.
   Otherwise it uses LibGit2Sharp status, falling back to Git status if it rejects a
   split index. Both routes to Git run `git --no-optional-locks status --porcelain=v1 -z
   --renames --untracked-files=no` without an ignore override. Git gives the configured
   per-submodule setting precedence over `.gitmodules`, then `diff.ignoreSubmodules`,
   while keeping staged gitlink changes visible.
- **Avalonia buttons call view model methods from code-behind:** the view models expose plain methods (async where needed) plus `bool` busy properties (`LiveWatch.CanToggleLive`, `IndexCache.IsIdle`), not `ICommand` objects, so Avalonia buttons wire `Click=` handlers that call the method. Async calls go fire-and-forget through `GitWizardUI.Services.TaskFaultLogging.RunAndLogFaults` (`_ = vm.FooAsync().RunAndLogFaults("...")`), which logs any fault to `GitWizardLog` instead of leaving it unobserved. Filter/Group/Sort sidebar buttons carry their enum value in `Tag` (set via `{x:Static}` in MainWindow.axaml) and share one Click handler per row that routes it to `ToggleFilter`/`ToggleGroupMode`/`SetSortMode`.
- **Avalonia bindings don't apply the target property's `TypeConverter`** - binding a *string* to a `Thickness` property - e.g. `RepositoryNodeViewModel.ItemPaddingString` -> `Padding` - throws `InvalidCastException` on every realized row during scroll. Avalonia's default converter *does* handle string->primitive, string->enum (`FontWeight`), and string->`IBrush` (`StatusColorHex`->`Foreground`), but NOT `Thickness`. Use an explicit `IValueConverter` (`StringToThicknessConverter`) and keep the VM framework-agnostic (string in, convert in the view).
- **`LibGit2Sharp.Repository.IsValid(path)` is not fully non-throwing:** it returns `false` for a plain non-repo directory, but *throws* `LibGit2SharpException` for other conditions - notably git's "repository path ... is not owned by current user" ownership protection and unsupported repository formats (`extensions.refstorage` for `reftable`, `unknown object format 'sha256'`). `GitWizardRepository.Refresh` guards `new Repository(...)` with `IsValid` to skip stale/non-repo cache entries without spamming first-chance `RepositoryNotFoundException`, and that check lives **inside** the existing try so `IsValid` exceptions reach the catch block. A zero-byte `.git` file is also treated as a non-repository (excluded by discovery and returning `NonRepository` on refresh), while non-empty malformed `.git` files still throw from `IsValid` and remain visible in `Repositories` with `RefreshError`. Only paths where `IsValid` returns `false` (or the `.git` file is zero-byte) enter non-repository probe memory; ownership-blocked repositories (`ownership-blocked: needs safe.directory`), unsupported-format repositories, unreadable indexes, and missing-object failures remain visible in `Repositories` with `RefreshError` and never enter probe memory. Don't hoist the `IsValid` call outside the try.
- **Refresh vs discovery/UAC:** ordinary GUI Refresh re-checks cached repository paths (`~/.GitWizard/repositories.txt`) without MFT discovery or UAC. A missing cache triggers discovery. Shift+click Refresh forces a fresh scan (discovery purpose `Rebuild`) without clearing the caches first; an unusable or partial outcome preserves the previous list, published report, and displayed rows instead of clearing them up front. Replacing the prepared discovery owner disposes the previous one. Starting Live transfers that owner to the coordinator's watch preparation; a disposed, faulted, or mismatched owner is replaced.
- **Temp directories are excluded by default:** discovery and Live ignore every profile's
  `AppData\Local\Temp` (any drive/profile), the process's %TEMP%/%TMP%, and `/tmp`/`$TMPDIR`,
  via the shared `TempDirectories.IsTempPath` check. A search root configured inside a temp
  directory opts that subtree back in; `includeTempDirectories: true` disables the exclusion
  globally. Test fixtures live under temp, so fixture-based discovery tests pass
  `includeTempDirectories: true` explicitly.
- **Network mounts below a search root are not walked:** `NetworkMounts.PathsToPrune` adds every
  mount `DriveInfo` reports as `Network` strictly below the root to the walk's pruned paths, without
  marking discovery partial. A search root on or inside a network mount opts in, nested shares
  included.
- **Avalonia UI updates:** `RefreshCoordinator.SendUpdateMessage` coalesces status posts (at most one UI update in flight) so a large/recursive scan can't flood the dispatcher and wedge the window ("Not Responding"). Don't revert it to `_ui.Post` per message.
- **`ApplyFilterAndGrouping` rebuilds and swaps on the UI thread:** `RefreshAsync` awaits with `ConfigureAwait(false)`, so its tail (and the search debounce) reaches `RepositoryListViewModel.ApplyFilterAndGrouping` on a thread-pool thread. `AllRepositories` and `PendingGroups` are plain collections owned by the UI thread, so that call posts the whole rebuild plus the `Repositories` swap and its `AfterRepositoriesSwap` hook to the UI thread via `_ui.Post` when `!_ui.IsOnUiThread`; the enumeration and clearing in `ApplyFilterAndGrouping` run on the UI thread, and no lock guards them. `RefreshAsync` does not wait for the posted rebuild. Visual-tree access (e.g. `ScrollViewer.Offset`) also requires the UI thread.
- **Scroll preservation on refresh (`MainWindow.RestoreScrollAnchor`):** the `Repositories` swap resets the `ListBox` to the top. Restoring is NOT a one-shot `ScrollViewer.Offset` set - under `VirtualizingStackPanel` the scrollable extent is an *estimate* that's wrong until layout settles (AvaloniaUI/Avalonia#17460/#17848), so a single offset set lands against a stale extent and is silently clamped (the old symptom: "scroll did nothing"). The working recipe is a **closed loop**: `ScrollIntoView(anchor)` *once* to materialize it, then a bounded `DispatcherTimer` measures the anchor row's actual Y each layout pass and corrects `offset += containerY + above` until it reaches the top (converges in 1-2 passes). Don't re-call `ScrollIntoView` each pass (it re-aligns a partly-off-top row and fights the nudge -> oscillation). `ScrollIntoView` alone does NOT top-align, and a two-step ScrollIntoView trick is unreliable with variable row heights. **Headless does NOT reproduce the bug** (a single offset set sticks when layout is pumped synchronously) - validate scroll/extent timing in a real (not headless) desktop window.
- The during-refresh jump-to-top (list empties + streams back from row 0) is a *separate, accepted* behavior, not the swap reset: `RefreshAsync` `Repositories.Clear()`s at the start and `AddRepository` streams rows back via `Repositories.Add`. Keeping scroll through the whole scan would mean not mutating the visible list during refresh (losing live per-row feedback) or an in-place diff (fights the sort/group atomic-swap perf path). Deliberately left as snap-back-after-refresh.
### Unresolved upstream branch remotes

`GitWizardRepository.ResolveTrackedBranch` handles URL-valued or stale `branch.<name>.remote` values, including those introduced by `gitdir:` conditional includes, and deduplicates warnings per refresh.

- Git permits a branch's remote to be a URL ("fetch from this URL") or a remote that is no longer configured, and either can be true only via a `gitdir:` conditional include that a standalone, repository-less config read never evaluates.
- `GitWizardRepository.ResolveTrackedBranch` (`GitWizardRepository.UpstreamDiagnostics.cs`) is the single decision point `CollectBranches` and `RefreshRemoteDivergence` both call: it resolves the upstream through native `Branch.TrackedBranch` (which reads the repository's own config and therefore does evaluate `includeIf`), catches only `InvalidSpecificationException`, and otherwise treats a `null` result as untracked.
- A `Configuration.BuildFrom` read of the common repository's `config` file (never `Branch.RemoteName` or `Repository.Config`, which would drop a linked worktree's shared config - see the file header) supplies the value named in the diagnostic when `TrackedBranch` merely returns `null`.
- Only when `TrackedBranch` throws `InvalidSpecificationException` instead - typically because a conditional include overrides an otherwise-valid base value to a URL, which that repository-less read never evaluates - does `GetEffectiveUpstreamRemoteViaGit` run `git config --null --get branch.<name>.remote` in the repository's own working directory instead, since only that (or native resolution) evaluates `includeIf`; neither read decides anything, each only names the value the diagnostic reports.
- The branch reports as untracked (`HasUpstream = false`, remote divergence 0/0) with one Warning per (common repository, branch, value) for the lifetime of one refresh (`UnresolvedUpstreamDiagnosticScope`, opened once per outermost `Refresh`/`GitWizardReport.Refresh` call and flowing into parallel worker branches via `AsyncLocal`).
- Warnings are deduped across worktree paths via the common repository directory read from the gitdir's `commondir` file (falling back to the gitdir itself when no `commondir` file exists), not a path-suffix heuristic.
- Branch inventory checks that `branch.<name>.remote` names a configured remote before resolving `Branch.TrackedBranch`. It reads the common config standalone and asks Git for the effective branch remote values when a conditional include can override them. This keeps the native config available for later branch, default-branch counterpart and stash lookups on the same handle.

## Refresh concurrency

- **One refresh per repository object at a time:** `GitWizardRepository.RefreshWithOutcome`, `RepositoryIndexRefreshService.Refresh` and `GitWizardRepository.SerializeConsistently` all enter `_refreshGate` through `EnterRefreshGate()`, so a Live-watch refresh, a batch refresh and a report save of the same object serialize instead of interleaving field writes or tearing reads. `RefreshSubmodules` and `RefreshWorktrees` refresh different `GitWizardRepository` objects, each with its own gate, so the gate cannot self-deadlock. The gate is a `System.Threading.Lock` field, never serialized and never disposable; `RefreshGateContendedForTesting` is an internal test seam invoked only when a test attaches it and `TryEnter()` observes contention.
- **Cancellation is cooperative, and the timeout is a cancellation source:** `GitWizardReport.RefreshSingleRepository` runs `RefreshWithOutcome` inline on the `Parallel.ForEach` worker with a `CancellationTokenSource(RefreshTimeout)`; there is no `Task.Run` and no abandoned background task. `RunRefreshPhases` calls `ThrowIfCancellationRequested` before every phase (and before the size phase), and `RefreshSubmodules` and `RefreshWorktrees` pass the token down and check it per item. `RefreshLocked` catches `OperationCanceledException`, sets outcome `Cancelled`, and calls `MarkRefreshFailed("Timed out", ...)` exactly once. `GitWizardRepository.Refresh` takes the same token for callers outside a batch.
- **Single owner of refresh bookkeeping:** `RefreshWithOutcome` times itself with `RefreshClock` inside the gate and is the only writer of `RefreshTimeSeconds`; callers read it back. `RefreshLocked` clears the stale `RefreshError` when the repository handle opens. Separately, `RefreshSingleRepository` records a probe for a `NonRepository` outcome and removes it for other outcomes. `PruneNonRepositoryPaths` consults those probes.
- **Dictionary locking protects report membership:** `RefreshSingleRepository` looks up or inserts entries under `lock (Repositories)`. Both prune methods take the same lock to remove entries, `GetRepositoryPaths` takes it to copy the paths, and `CreateSerializationNode` takes it to snapshot the entries (`NonRepositoryProbes` is copied under its own lock the same way). The save methods then serialize each top-level repository one at a time under its `_refreshGate` into a detached JSON tree before opening the file, covering top-level and parent-driven submodule/worktree refreshes (a `Refresh` called directly on a child `Submodules` or `Worktrees` instance takes only the child's gate). Direct readers such as `GitWizardSummary.FromReport` enumerate the live dictionary without the lock and must not race a membership change.
- **No parallelism over one LibGit2Sharp handle:** `RefreshSubmodules` and `RefreshWorktrees` iterate with sequential `foreach` on the thread that owns the parent `Repository`; only the outer `Parallel.ForEach` in `GitWizardReport.Refresh` fans out, over distinct repository objects. Their `Submodules` and `Worktrees` dictionaries stay guarded by `lock`.
- **Progress counters are atomic:** `GitWizardReport.Refresh` counts completions with `Interlocked.Increment`; discovery progress in `RepositoryDiscoveryCoordinator.CrawlRecursiveRootsAsync` counts from a sequential loop. `RefreshCoordinator` holds its progress total and count as plain `int` fields beside a `volatile bool _progressActive`, never `int?`.
- **Update-handler callbacks run synchronously on the invoking thread:** `GitWizardReport.Refresh` calls `StartProgress` before the parallel loop; callbacks from different workers can overlap. On the desktop, `RefreshCoordinator` enqueues row commands in `_uiCommands` for the dispatcher to drain and coalesces status posts. The CLI `UpdateHandler` guards repository bookkeeping with `_stateLock` and writes progress synchronously to stderr under `_progressLock`; under `--verbose` that includes discovery walk totals, at most one line per second.

## Verification sources

- Discovery policy/publication: `GitWizard/Discovery/`, `GitWizard/Discovery/IndexCandidateSelector.cs`, `git-wizard/Program.Report.cs`, `git-wizard/Program.Discovery.cs`, `GitWizardUI/ViewModels/RefreshCoordinator.cs`.
- Cache/session ownership: `GitWizard/MftIndexSession*.cs`, `GitWizardReport.cs`, `MftIndexCachePolicy.cs`, `MftIndexCacheInspection.cs`, `MftIndexCacheMaintenance.cs`, `GitWizardUI/ViewModels/IndexCacheViewModel.cs`, `GitWizardUI/ViewModels/PreparedDiscoveryIndexStore.cs`.
- Desktop admission/Defender: `GitWizardUI/Program.cs`, `GitWizardUI/DesktopInstance.cs`, `git-wizard/Program.cs`, `GitWizard/WindowsDefender.cs`.
- UI queue, filter and scroll: `GitWizardUI/ViewModels/MainViewModel.cs`, `GitWizardUI/ViewModels/RefreshCoordinator*.cs`, `GitWizardUI/ViewModels/RepositoryListViewModel*.cs`, `GitWizardUI/ViewModels/RepositoryCommandsViewModel.cs`, `GitWizardUI/ViewModels/IndexCacheViewModel.cs`, `GitWizardUI/ViewModels/LiveWatchViewModel*.cs`, `GitWizardUI/ViewModels/SearchDebouncer.cs`, `GitWizardUI/ViewModels/StatusHeaderViewModel.cs`, `GitWizardUI/Views/MainWindow*.cs`, `GitWizardUI/Views/MainWindow.axaml`, `GitWizardUI/Converters/StringToThicknessConverter.cs`.
- Upstream configuration and its nested diagnostic scope: `GitWizard/GitWizardRepository.UpstreamDiagnostics.cs`, `GitWizard/BranchInventoryReport.cs`, `GitWizardTests/Repository/Refresh/RefreshConcurrencyGateTests.cs`.

# Watch and recovery

The pipeline lives in `GitWizard/Watch/` behind `IVolumeChangeSource`. Library
behavior belongs to MFTLib's [watch lifetime](../external/MFTLib/docs/watch-lifetime.md),
[checkpoint loss](../external/MFTLib/docs/checkpoint-loss.md),
[broker lifetime](../external/MFTLib/docs/broker-lifetime.md) and
[block ownership](../external/MFTLib/docs/block-ownership.md) contracts. This page
describes git-wizard's adapters and consumers, not a second library specification.

## Windows adapter

`IndexVolumeChangeSource` owns a `MftIndexSession`, adopting a prepared owner only when it is usable and its parsed root-key set exactly matches. Otherwise it disposes that owner and opens a replacement. Fresh opens forward throttled scan progress; adopted owners do not reopen. Directory roots keep their configured identity, while watch/checkpoint observations identify their volumes. See [directory-root integration](directory-root-integration.md) for alias policy, sibling readiness and overlapping-view routing.

The adapter maps `Changed` into volume batches and consumes `WatchChanged`, one
subscription per index. It uses `WatchFault.IsRecovering` for recoverability, reads
`WatchChange.Watch.State` / `Watch.Version`, seeds from `RootStatus.Watch` and
handles `WatchChange.Fault` of every event, after the state and whether or not
its version was still news. The event and recovery classification
contracts are defined in the linked MFTLib documentation.

Equal and older versions are ignored. Every event takes a new version, so only a change of state publishes readiness, records a transition or queues a CaughtUp; a fault that leaves the state as it was does none of these. Recovery reconciliation runs off the library callback thread and publishes CaughtUp only if the state has not changed since. The fault of an event remains the source of fault diagnostics and terminal-drive policy; a recoverable fault arrives with the drive already `Recovering` and does not exclude it. No recovery timer or status polling is used.

The source records the drive's `.git` and bare `HEAD` marker paths when recovery starts and, once
the recovered watch has caught up and before it publishes `CaughtUp`, delivers
the difference as ordinary change entries
(`IndexVolumeChangeSource.RecoveryReconciliation.cs`): a vanished marker as
`Deleted` (emitting the bare repository root for a vanished bare `HEAD` marker), a new one as `Created`, and a surviving one as `Modified` so its
repository is refreshed. `RepositoryWatchService` applies its usual membership,
scope and refresh rules to them.

Otherwise the observation stays pending: a recoverable fault is followed, and a terminal one is excluded by its own notification. A fault that lands just after the publication is published by its handler over it. `OnWatchFaulted` excludes a nonrecovering drive and raises optional `IVolumeChangeDiagnostics.DriveFailed` while healthy drives continue. The adapter reads `RootWatchStatus.IsRecoveryStopped` for journal-warning refreshes; consumers do not infer exhaustion from failure text or a retry count. A failed `StartWatchingAsync` whose root's `RootWatchStatus` is `Recovering` (or already `CatchingUp`/`CaughtUp`) keeps the drive usable, records the recovering state, and follows MFTLib's recovery rather than excluding the drive; a start refusal with no recovery pending excludes the drive and raises `DriveFailed` stating that a rescan of that drive is needed, classified from `RootWatchStatus`, the block origin and the exact exception type rather than exception text; other start failures keep their own message. A drive that reads `Recovering` when its startup catch-up wait faults is followed the same way instead of being excluded. The arm reports the drives the source itself excluded and does not classify the index's watch state, so a drive whose fault MFTLib is still settling or recovering is not excluded. MFTLib's linked watch/checkpoint contracts define fault classification.

A rename with an unresolved current path delivers `Deleted` at its known previous path; an unresolved previous path leaves the current `MovedIn` or `Created` mapping unchanged. A change delivered to the adapter with no usable path (volume views; directory views filter pathless events in MFTLib before delivery) emits no batch and logs its `FileChange.Name` and drive at verbose level without stopping the watch.

When the faulted drive reports a `JournalCheckpointLossDetection.LiveWatch` or `ScanCatchUp` loss the source first raises `IVolumeChangeDiagnostics.JournalWarningDetected` with the drive's refreshed hint; an unrelated fault raises no warning and leaves the open's standing report untouched. Arm-time `JournalCheckpointLossDetection.RootOpening` losses, including a cache-declined drive's discarded checkpoint, reach the arm result as `JournalWarning`s. The rescan that replaces a cache-only adoption clears MFTLib's `RootOpening` report, so `MftIndexSession` retains each rescanned drive's opening loss beforehand and the warning keeps its needed size; a newer library report takes precedence.

When the last usable drive is excluded the source raises `SourceDied` once and closes the output channel; a recovering drive keeps the source alive. Subscriber faults reach the reader as errors. Shutdown detaches index handlers and stops the pump before disposing its owner.

### Capacity exhaustion

A `WatchFaultKind.CapacityExhausted` fault signals that a drive's index block could not store at least one journal change even after growing.

- `WatchFaultKind.CapacityExhausted` occurs when `RootBlockStatus.IsCapacityExhausted` reads true because the drive's block could not store at least one journal change even after growing.
- It is not a watch failure: the source logs a warning that names the drive and says a rescan restores a complete index, keeps the drive usable, keeps delivering later changes, and neither excludes the drive nor raises `DriveFailed`.
- The source also publishes a `CapacityWarning` for the drive (its letter, the fault's message as `Detail`, and `RescanEffect`, what a rescan does) through `IVolumeChangeDiagnostics.CapacityWarningsChanged` and `CurrentCapacityWarnings`.
- Each drive's `CapacityWarning` is published once per drive from the fault, and after each arm's catch-up for every watched drive whose block already reads `IsCapacityExhausted` (`Detail` is `CapacityWarning.FlaggedBeforeWatchDetail` unless the catch-up's own fault raised it).
- A drive's warning clears at the first watch-state change the source accepts after its published block reads `IsCapacityExhausted` false, which is when a rescan of that drive (MFTLib's recovery, for one) has published a replacement.
- A new arm rebuilds the capacity-warning set from the blocks.
- A capacity warning is not a `JournalWarning`, and the journal warnings' ignore setting does not cover it.
- Discovery reports such a root as failed with the message that its index block could not store a journal change and needs a rescan.
- Watch preparation rescans such a root (`RepositoryDiscoveryCoordinator.NeedsScan` is true for `DiscoveryPurpose.Watch`).
- That preparation rescan is the remedy both consumers offer: restarting Live or `--watch` rescans every flagged drive before the watch arms.

## Linux adapter

`FanotifyInterop` is the P/Invoke layer plus capability probe for the `fanotify` counterpart (`Available` / `RequiresElevation` / `UnsupportedKernel` / `UnsupportedFileSystem`, kernel floor 5.9). Probed by `LiveWatchViewModel` through `VolumeChangeSourceFactory.ProbeLinuxCapability` to enable Live mode on supported kernels and filesystems while gracefully disabling it with user-facing reasons on older kernels or unsupported filesystems.

### Fanotify volume change source

`FanotifyVolumeChangeSource` is the `IVolumeChangeSource` backend for whole-filesystem change detection via fanotify.

- It emits every batch under the single routing volume `/` (`LinuxWatchRouting.Volume`, also the only startup watch volume), using marked roots only for native arming, readiness and error attribution.
- A directory arriving through `FAN_MOVED_TO` is emitted as `MovedIn`; file creation and file moves stay `Created`.
- Each decoded handle carries the event's filesystem identifier (`FileHandleKey` includes it), and `MountRootTable` remembers the marked root paths grouped by filesystem.
- Each decoded batch opens a short-lived descriptor on the first registered root that currently reaches the event's filesystem (a root that was renamed, removed, overmounted or unmounted is skipped because its path no longer reaches the filesystem), resolves that batch's handles through it for `open_by_handle_at`, and closes it.
- Because no descriptor is held between batches, a plain `umount` of a watched filesystem is never blocked.
- Resolved paths carry the prefix of the mount that produced them: when a batch reaches a filesystem through a different root than the previous batch, or no root reaches it, that filesystem's cached handles are discarded before the cache is consulted, so a detached mount's prefix is never emitted.
- An event whose filesystem has no reachable root is dropped, and an event from an unmarked filesystem is skipped.
- Every re-arm, including empty and initialization-failed attempts, forgets the registered roots and cached handles; disposal does the same.

### Linux helper defaults

The library defaults stay in-process on Linux, the helper writes no GitWizard state, and tests are forbidden from launching `pkexec`.

- `VolumeChangeSourceFactory.Create` and `RepositoryDiscoveryDependencies.CreateDefault` return `FanotifyVolumeChangeSource` on Linux, because only GitWizardUI dispatches the helper flag and a pkexec start of any other host would run the wrong program as root.
- The CLI never uses the helper, because `--watch` relaunches itself through sudo first.
- The helper writes no GitWizard state; the published apphost extracts its native libraries before managed startup (see [Linux Live elevation](manual-test-plan.md#linux-desktop-live-elevation-pkexec)).
- The test assembly calls `LinuxWatchHelperLaunch.ForbidPkexec()`, which refuses any start info whose file name is `pkexec`, bare or as a path.

### Desktop composition

GitWizardUI composes the Linux helper itself and exposes the same watch interfaces as in-process watching.

- `DesktopLinuxWatchSource` (`GitWizardUI/Services`) builds the desktop's coordinator so its Linux source is `FanotifyVolumeChangeSource` when root and otherwise `ElevatedHelperVolumeChangeSource.CreatePkexec` with the desktop's own executable path passed explicitly; creating either starts nothing.
- `ElevatedHelperVolumeChangeSource` implements `IVolumeReadiness` (`FilesystemMarks`), `IPumpLifecycle` and `IVolumeChangeDiagnostics` (drive failures only), so readiness and errors read as they do in process.

### Helper launch

`ElevatedHelperVolumeChangeSource` validates roots locally and launches the desktop executable through pkexec once per arm.

- `ElevatedHelperVolumeChangeSource` is armed once: relative roots and roots this unprivileged process can prove missing (not found, or not a directory) are excluded locally, and no remaining root means no launch.
- Otherwise the source raises `IElevationConnection.Connecting`, starts `pkexec --disable-internal-agent <the executable path the desktop supplied, its own Environment.ProcessPath> --linux-watch-helper` with all three streams redirected through an injectable `LinuxWatchHelperLauncher`, and sends the arm request.
- A `dotnet` host executable path (`dotnet GitWizardUI.dll`) is refused before any launch with a fixed sentence that Live elevation needs the GitWizardUI executable itself.
- Before the helper's `hello`, the exit code is pkexec's: 126 reports that authentication was cancelled.
- Exit 127 can mean the dialog was dismissed, authorization failed, or no polkit authentication agent is available.
- A pkexec start that fails with file-not-found reports that polkit's pkexec is not installed and that starting GitWizardUI as root needs no prompt; any other start error (permissions, for example) reports the generic helper-start failure.
- Those words become the arm error for every root, so the coordinator returns an unusable startup and the UI shows `Live watch could not start: <message>` with Live off.

### Helper protocol

`LinuxWatchHelperHost` speaks a bounded JSON-lines protocol over stdin and stdout, filters filesystem events to armed roots, and batches readiness updates.

- `LinuxWatchHelperHost` (dispatched by `GitWizardUI.Program.Run` before the single-instance mutex and Avalonia) refuses unless the effective user id is 0, then runs `FanotifyVolumeChangeSource` and speaks `LinuxWatchHelperProtocol`, one JSON object per line with a `type` member.
- Requests: `arm` (`roots`, absolute paths) and `watch`.
- Helper frames: `hello` (`protocol`), `armResult` (`errors`, root to message), `readiness` (`volumes`: `volume`, `state`, `origin`, optional `exclusionReason` and `watchStateVersion`), `pumpStarted`, `batch` (`volume`, `entries`: `path`, `kind`), `driveFailed` (`volume`, `message`), `error` (`message`, a rejected request; the helper keeps serving) and the terminal `died` (`reason`).
- Because a filesystem mark reports the whole filesystem, the helper forwards only entries at, under or directly beside an armed root, plus decoded deletions of strict ancestors of an armed root (when another watched root on that filesystem remains reachable for handle decoding).
- The check uses hash-set membership over the entry's path components (the path and each ancestor against the armed roots and its directory against the roots' parents) plus, for deleted entries, a binary search of the sorted armed roots for one that starts with the entry's path and a separator, so an unrelated entry costs its path depth plus a logarithmic search, never a scan of the armed roots, and retained memory stays linear in the roots' bytes however deep they are.
- The helper bounds what the unprivileged peer can make it retain.
- An incoming request line is read as bytes and is limited to 16 MiB of UTF-8 excluding the newline (`LinuxWatchHelperLimits.DefaultMaximumRequestBytes`, that is 16,777,216 bytes of UTF-8 encoded JSON per request line, roughly 4,000 maximum-length (4,095-byte) unescaped paths, fewer when paths need JSON escaping, far more at typical path lengths; an estimate, not a supported root count).
- A longer request line is never materialized or parsed, the rest of it is discarded as it is read, and the helper sends an `error` frame (`Rejected request: the request exceeds 16 MiB.`) and keeps serving, like any other rejected request.
- Serialized frames queued for stdout and not yet written are limited to 64 MiB in total (`LinuxWatchHelperLimits.DefaultMaximumQueuedOutputBytes`), counted when a frame is queued and released when the single writer has written it, so order is unchanged.
- While arming, the helper does not forward the source's per-root readiness changes; it sends exactly one `readiness` frame carrying the settled full status list after the arm finishes and before `armResult`, so the arm costs one list however many roots the desktop lists, and later readiness changes (watch faults, exclusions) each send their own frame.
- Every multi-root transition is one snapshot and one event at its source, never a loop of per-root publishes: `FanotifyVolumeChangeSource` publishes its arm marks, an `fanotify_init` failure and a terminal pump failure each once (so source death sends exactly one `readiness` frame carrying every root excluded with the original reason, then `died`), and `ElevatedHelperVolumeChangeSource` publishes its local exclusions, a launch failure and a helper death once each.
- The client merges each `readiness` frame over the roots it excluded locally in one pass keyed by the watch key and sorts once, so those stay visible.

### Helper shutdown

The helper and client enforce deterministic exit codes, a one-second shutdown deadline, safe pre-hello termination of pkexec, and unexpected-exit handling.

- A frame that would exceed the 64 MiB queued-output limit means the desktop has stopped reading: it is not queued or dropped, the helper writes `Desktop stopped reading; N bytes queued` to stderr, and it stops through the same path as a failed stdout write, exiting 2 (or 3 when source death was already selected) and starting the shutdown deadline even though stdin is still open and the writer is stalled.
- No terminal `died` frame is awaited.
- It writes stdout through the raw descriptor, so a write to a closed pipe fails, and it exits on stdin end-of-input (0), a failed stdout write (2) or after `died` (3); a non-root start exits 1.
- The first stop reason selects the exit code, including when the terminal `died` frame cannot be delivered (source death selected 3, the `died` write then fails, and the helper still exits 3).
- Whenever the helper decides to stop (stdin EOF or a read failure, a failed stdout write, or source death after `died`) it starts one shutdown deadline of one second, even while stdin is still open.
- Pending terminal frames drain in order while the client can read them.
- If cancellation, native work, source disposal or terminal delivery is still pending at the deadline, the helper exits 4 and the kernel releases its descriptors.
- Until the helper's `hello` arrives, the launched process is pkexec still running as the caller and showing its dialog, and nothing is written to its stdin (pkexec reads none before it authenticates, so a large arm line could fill the pipe).
- Before `hello`, cancelling the arm or disposing terminates pkexec through `LinuxWatchHelperProcess.Terminate`: SIGTERM is sent through a pidfd opened right after the start, kept for the child's lifetime, and verified with a non-reaping `waitid` to be a child of this process (never by bare process id, since a reaped child's id can be reused by an unrelated process; if no pidfd can be had, it is not verified as our child, or the child had already exited, nothing is signalled).
- That termination closes the dialog when a process identity was acquired (the normal case, since `pidfd_open` exists on every kernel Live supports and fails only on descriptor exhaustion or a syscall filter).
- Without a process identity, the dialog stays until it is dismissed or answered, because pkexec reads no input while it is showing, so closing the pipe cannot end it (then a started helper reads end of input and exits), and the app still reports Live stopped; this is an accepted limit, and disposal's bounded-wait warning says the same.
- A self-caused end (when pkexec is signalled) is neither an authentication failure nor a death.
- After `hello`, the helper is root and is never signalled: cancelling the arm only abandons the caller's wait for the answer, while the arm request's pipe write is cancelled only by disposal, which also abandons a pending write, waits a bounded time for the input gate, closes stdin and waits a bounded time for the helper to exit.
- Any helper end the client did not request excludes the roots (only those not already excluded, so a root excluded at arming or by the helper's terminal `readiness` frame keeps its own reason, and nothing is published when none remain) and raises `SourceDied` once, replayed to a subscriber that attaches later; the UI stops Live and reports it.

## Membership and batching

When the source delivers a parent-folder deletion or move-away, every admitted
tracked repository below it is deleted (subject to the Windows sole-view
strict-ancestor limit in [directory-root integration](directory-root-integration.md)
and the Linux reachable-mount limit in the Linux adapter section above). The filter indexes strict ancestor prefixes, so a delete checks one
prefix and visits only its matching descendants, even when the journal no longer
knows the entry's type. Startup reconciliation uses the same strict-ancestor lookup
for buffered parent deletions before publishing inventory. The pump removes each
match from the live filter, allowing later creation to adopt it again. For a paired
Windows directory rename, the pump tracks known relative repository paths across
same-window hops (including through excluded folders) and queues admitted final
destinations for the existing flush-time repository probes (ordinary, gitfile and
bare, excluding paths inside `.git`). A folder that returns within the same window
can restore its deleted descendants through those probes too. No subtree walk runs
on arrival.

### Repository watch service

`RepositoryWatchService` is the platform-agnostic layer on top that groups tracked roots by volume, classifies change batches, and debounces events per window.

- It maps change batches through `GitWizard.Watch.RepositoryChangeFilter.ClassifyEntry`/`TryClassifyMovedInCandidate`, and dedupes/debounces per window.
- The filter set is live: a repository whose `.git` creation classifies under a search root (or whose ordinary, gitfile, or bare layout is probed from a moved-in candidate or created bare `HEAD`, `objects`, or `refs` entry) is adopted into that volume's running filter after passing Windows `FileAttributes.Hidden` admission when `skipHiddenDirectories` is enabled, and a deleted repository's root is dropped, so repositories created while Live runs are tracked for changes without restarting Live.
- Directory renames arrive as `Deleted` + `MovedIn` (see `IndexChangeMapping`): a `MovedIn` path under a tracked root classifies as `Changed`.
- An untracked `MovedIn` path under a search root (or a same-window replacement of a deleted tracked root that still passes its containing search root's admission policy) is checked for Windows `FileAttributes.Hidden` ancestors when `skipHiddenDirectories` is enabled, probed once at flush time via `RepositoryCandidateProbe` (ordinary `.git` directory, gitfile, or bare layout), and surfaces as `Created` on a hit.
- Probe-emitted `Created` events flush after the window's `Deleted` events so the UI's pending-delete rename correlation sees the old root first.
- It subscribes to optional drive diagnostics and optional `IVolumeScanProgress` before arming and detaches on shutdown.
- It publishes immutable `ScanErrors` snapshots for initial scan errors and later watch failures, immutable `ScanWarnings` journal-hint snapshots (where a mid-run `JournalWarningDetected` replaces the same drive's earlier hint), and immutable `CapacityWarnings` snapshots copied from the source's `CurrentCapacityWarnings` at arm and on every `CapacityWarningsChanged`.
- Both warning kinds raise `ScanWarningsChanged`, and it re-raises `ScanProgress`.
- `ScanErrorsChanged` fires outside the error lock, so a warning does not depend on a repository event.
- Sources without diagnostics retain their existing watch behavior.

### Repository change filter

`RepositoryChangeFilter` is I/O-free and cross-platform-testable.

- It finds the longest tracked root containing a path by looking up the path's ancestors in per-syntax root tables (Windows folds case, POSIX does not), so classification costs the path's depth, not the number of tracked repositories. A change is credited to that innermost root alone; the desktop then also refreshes each listed superproject that records the root as a submodule, so a nested repository that is not a submodule leaves the one around it alone.
- `AddRepositoryRoot` and `RemoveRepositoryRoot` mutate the tracked root set mid-run, single-threaded on the watch pump.
- `ClassifyEntry` is path-based and emits Changed/Created/Deleted for one entry.
- `TryClassifyMovedInCandidate` separately reports `MovedInCandidates` (untracked directories renamed into a search root, or a case-only rename of a tracked root, left for the service layer to probe - the filter itself never touches the filesystem).
- Both respect configured ignored paths and the temp-directory exclusion (`includeTempDirectories`).
- A repository not yet tracked (a `Created` root or moved-in candidate) is admitted through the path-only rules of `PathAdmission`, so with `skipHiddenDirectories` a new repository below a dot-prefixed directory is rejected without disk I/O while `RepositoryWatchService` asks it again, reading the Windows `FileAttributes.Hidden` attribute from disk, before adding a `Created` root and before probing a moved-in candidate. Change events inside a tracked repository are filtered separately by the ignored and temporary settings: a file name that a folder could not carry is still a change.
- `ClassifyEntry` also drops lock-only noise: an entry inside a tracked repository's `.git` directory, at any depth, whose final component ends with `.lock` (`index.lock`, `HEAD.lock`, `refs/heads/x.lock`, `worktrees/<name>/index.lock`) is not a change, because git takes and releases those files for read-only commands such as `git status` and the journal records each one.
- The rule is a fixed suffix on a fixed directory, always on, with no setting.
- A batch is reported as changed when it holds any other entry for the repository: a real index rewrite renames `index.lock` onto `index`, which the journal mapping delivers as `Deleted` for `.git\index.lock` plus `Created` for `.git\index`, and `.git\index` is not a lock file.
- A `.lock` file in the working tree (`Cargo.lock`) is an ordinary change.
- Under `-v`, the pump logs `Live watch: <root> changed; first triggering path <path>` each time a `changed:` event is queued.
- Paths compare through `GitWizard.WatchPath`, which retains a path's syntax (Windows-rooted vs POSIX) instead of rewriting separators, so a POSIX root is reported back as `/repos/repo-a` rather than `\repos\repo-a`.

## Consumers

### CLI watch consumer

The CLI dispatches the elevated broker child before normal startup and runs `--watch` through the platform source factory and discovery coordinator.

- `Program.cs` dispatches the elevated `--broker` child through `ElevatedEntryPoint.RunBrokerIfRequested` before normal startup.
- `--watch` uses the platform source factory (`IndexVolumeChangeSource` on Windows) and prints `changed:` / `created:` / `deleted: <root>` (`changed:` means a tracked repository saw activity other than transient git lock files).
- `--watch` prints each new or changed `scan error on <drive>: <message>` once while the stream is live.
- `--watch` prints each journal hint line when it first appears and again when its wording changes (a live-watch loss rephrases the drive's arm-time hint).
- `--watch` prints each drive's capacity warning once as `Index on <drive>: could not store a journal change (<detail>). ... Restart git-wizard --watch to rescan <drive>:.` without prompting.
- CLI `--watch` runs `RepositoryDiscoveryCoordinator.PrepareWatchAsync` with the readable cached list as retained exact roots, so cached repositories on drives outside the configured search roots stay in discovery and in the journal watch's selected drive set; it replaces `repositories.txt` only with a publishable outcome.
- Repositories created since the previous cache write are therefore tracked without a rename.
- Discovery respects the configured ignore, hidden-directory and temp-directory policies.
- This adds startup latency at each CLI watch start; it does not launch an additional MFT broker or elevation prompt.
- An empty discovery clears the repository-list cache and the CLI reports that there is nothing to watch; an unusable discovery preserves the previous list and exits 1.

### Desktop watch consumer

`LiveWatchController` forwards `ScanErrorsChanged` and `ScanProgress`; the UI shows "Scanning D: (n of N), x of y records" with a progress bar next to the amber Live button until the watch reports started (green), the start fails, or Live stops. The UI posts warning changes through its dispatcher even without repository events. A drive-specific failure keeps Live active on healthy drives. A Live run that ends in source death keeps the drives' journal hints and capacity warnings on screen; a user-initiated stop, a failed start and an unusable startup clear them. Capacity warnings show as orange lines under the journal hints and as cards in Settings' Journal Warnings section; a card's **Rescan** button stops and restarts Live (`LiveWatchViewModel.RestartLiveToRescanAsync`), whose watch preparation rescans the flagged drive, and is refused with a reason on the card while a refresh runs or Live is unavailable. Terminal loss retains the existing stop policy and at most three elevated respawns. An unelevated Linux desktop is not elevated, so a declined prompt, failed authorization or helper death never respawns or prompts again.

## Readiness

`Started` and green Live describe `RepositoryWatchService.PumpAsync` startup, not catch-up completion or the source's own reader loop. `IVolumeReadiness` exposes immutable per-volume `CatchingUp`/`CaughtUp`/`Excluded` state and backing origin. Windows readiness follows version-checked library watch observations and catch-up waits; all views on a volume must catch up before that volume is ready. Linux marks report `CaughtUp` when installed, with no historical backlog. `RepositoryWatchService.Ready` fires once after startup batches are delivered, the source's reader loop is active (`IPumpLifecycle.PumpStarted` when implemented: already complete after arming on Windows, and completing later on Linux once `FanotifyVolumeChangeSource.PumpEventsAsync` begins running on its pool thread, forwarded as `pumpStarted` by the elevated helper), and readiness settles with a caught-up volume; terminal/cancellation state wins publication races.

### Startup progress and buffer reconciliation

Watch startup reports phase progress to consumers and reconciles buffered startup events by probing only distinct repository-relevant targets.

- `LiveWatchController` forwards `Ready`, `VolumeReadinessChanged` and `StartupProgress`; the CLI prints `ready:` (grammar in README) and, under `-v`, timestamped `drive:`/`startup:` lines.
- `RepositoryDiscoveryCoordinator.PrepareWatchAsync` takes an `IProgress<WatchStartupProgress>` because the arm and catch-up complete before any consumer holds the source.
- `RequestingElevation`/`BrokerConnected` come from `BrokerSession.Connecting`/`Connected`, or on Linux from the pkexec helper source's `IElevationConnection.Connecting` (the launch) and `Connected` (the helper's `hello`).
- Broker process existence is never readiness evidence.
- Reconciling the startup buffer collects every buffered entry's reconciliation targets first and probes each distinct target once, in first-seen order.
- Only a path that can be a repository root is a target: the parent of a `.git` entry; the entry's directory when the entry's leaf is `HEAD`, `objects` or `refs` or its directory's name ends in `.git` (a bare repository created in the window journals no `.git` leaf; a directory named exactly `.git` and anything inside a `.git` directory never qualifies); and the nearest repository root already in the inventory at or above the entry, so a known repository deleted with only a deep child entry buffered is removed.
- An ordinary file costs no probe, so the probe count is bounded by the repository-relevant paths, never by the number of buffered files.
- Reconcile needs no probe of an unknown directory holding only working-tree entries: the discovery read that precedes it is taken after catch-up, so the index inventory already carries every repository whose `.git` predates the catch-up tip and the buffer carries every `.git` created after the cursor.
- `WatchStartupProgress.Completed` and `Total` count probed targets against the distinct total and the CLI prints `startup: reconciling <probed>/<total>` every 50,000 targets.
- Cancellation is observed per buffered batch, per probed target, and per batch of the startup replay in `RepositoryWatchService.PumpAsync`; that replay reports no progress of its own.
- The UI still correlates delete/create pairs by remote URL.

### Desktop readiness display

Desktop readiness uses one reserved, nonwrapping toolbar line; per-drive state, origin, and failure reasons are shown only in its tooltip and the Index Cache Status window, sharing LiveWatchViewModel.LiveVolumes. The readiness tooltip and Index Cache Status window list recent watch transitions separately from current volume readiness. Each change of state is retained as its own observation even when recovery is immediate. The list retains up to 64 observations for 30 seconds and clears on an explicit Live stop or a new run. It is in-memory only and is not part of report.json. UI summary updates on later snapshots do not re-emit RepositoryWatchService.Ready. Cache-status refresh remains independent of live readiness updates.

## Verification sources

- Windows: `GitWizard/Watch/IndexVolumeChangeSource*.cs`, `IndexChangeMapping.cs`, `VolumeReadiness.cs`, `WatchStartupProgress.cs`.
- Linux: `GitWizard/Watch/Linux/Fanotify*.cs`, `GitWizard/Watch/Linux/MountRootTable.cs`, `GitWizard/Watch/LinuxWatchRouting.cs`; the pkexec helper boundary in `GitWizard/Watch/Linux/ElevatedHelperVolumeChangeSource*.cs`, `LinuxWatchHelper*.cs` and `GitWizard/Watch/IElevationConnection.cs`.
- Membership/readiness: `GitWizard/Watch/RepositoryWatchService*.cs`, `GitWizard/Watch/RepositoryChangeFilter*.cs`, `GitWizard/Discovery/RepositoryDiscoveryCoordinator*.cs`.
- CLI: `git-wizard/Program.cs`, `Program.Watch*.cs`; desktop: `GitWizardUI/ViewModels/LiveWatchController.cs`, `GitWizardUI/ViewModels/LiveWatchViewModel*.cs`, `GitWizardUI/Views/MainWindow.axaml` and `IndexCacheStatusWindow.axaml`.

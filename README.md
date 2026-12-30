# GitWizard

Scan, organize, and manage all the git repositories on your machine. Find duplicates, spot uncommitted work, and clean up old project copies.

![GitWizard UI](Screenshots/GitWizardUI.png)

## Features

- **Fast repository discovery** - uses NTFS MFT parsing on Windows for near-instant scanning across all drives
- **Status at a glance** - see pending changes, unpushed commits, and errors per repo
- **Filter** by pending changes, detached heads, submodule issues, repos you've committed to, merged ("downstream") branches, unpushed commits, or stashes
- **Group** by drive or remote URL to find duplicate clones; drives group by letter regardless of path case
- **Sort** by path, last commit date, remote URL, size on disk, prunable count (merged branches plus merged stashes), or stale branches (oldest unmerged local-only branch first). Working Directory sorts paths in ascending order (case-insensitive on Windows, ordinal elsewhere), including within groups, and keeps arriving refresh and Live rows in path order
- **Repository sizes** appear beside every row after measurement, with totals on group headers
- **Search** to quickly find repos by path
- **Deep refresh** per repo with remote fetch and index update
- **Index refresh warnings** flag old Git index locks and status checks over one second with stale cached file information for unchanged tracked files. Only slow repositories run a read-only Git evidence probe; index-file age is irrelevant. Hover over the row's warning for the reason, then use **Refresh index** in its context menu. The action removes a lock only if it is still older than 10 minutes, no `git` process is running anywhere on the machine, and an exclusive file-open probe succeeds. Otherwise it preserves the lock and warning and explains the refusal on the row. It then updates the index stat cache and refreshes status.
- **Clean** per repo - rows show a badge such as `3 merged · 2 stashes · 1 local-only` (refresh checks ancestry and identical content only); Clean runs the full check, including squash and rebase merges, confirms, then deletes merged branches and drops merged stashes, logging a restore command for each one. Before dropping, every listed stash is archived under `refs/git-wizard/stash-archive/<sha>`, so a stash list that changes mid-run cannot lose a stash that was listed; a stash pushed during the run is stored back if a drop hits it, with one narrow crash window ([prune output](docs/report-schema.md#prune-output-prune) explains the archive refs and restoring)
- **Live mode** - opt-in repository monitoring (Windows USN journal, Linux fanotify with kernel 5.9+) updates changed, created, deleted, and renamed repositories after one elevation prompt
- **Cross-platform desktop** - Avalonia app runs natively on Windows, macOS, and Linux; library and CLI run everywhere

## Getting Started

The GitWizardUI build is available as an asset on the [releases page](https://gitea.fleet.sticktoitive.net/schoen/git-wizard/releases).

Download the latest release from the [Releases](https://github.com/mtschoen/git-wizard/releases) page,
or run `.\init.ps1 -Build` on Windows or `./init.sh --build` on Linux and macOS to build from source.
The build uses [MFTLib](https://github.com/mtschoen/MFTLib) from a Git submodule. See
[building and testing](docs/testing.md#build) for the required native and managed build steps.

On macOS, these two commands build `artifacts/macos/GitWizard.app`, with the GitWizard name and
icon (needs the .NET 10 SDK and the submodule checked out):

```bash
dotnet build external/MFTLib/MFTLib/MFTLib.csproj -c Release -p:Platform=x64
python3 scripts/build_macos_app.py
```

The app is self-contained and signed ad hoc for local use; it is not notarized or a release asset.

On first run, configure your search paths in Settings. GitWizard will scan those paths for git repositories and cache the results for fast subsequent launches.

The default CLI report prints a human-readable attention overview listing the repositories that need attention,
followed by one run summary (created, refreshed and skipped callback counts) and any
ordering warnings. Dirty, unpushed, stale, merged-branch, behind-remote, index-needs-refresh, detached-head and
not-publish-ready reasons are shown. Each unhealthy submodule, and each state that could not be determined
(worded `unknown`), takes a line of its own naming the repository, the submodule and the reason.
Use `git-wizard --json > report.json` for a strict JSON report, or add
`--minified` for compact JSON. Progress and verbose debug logging use stderr during
report execution; report warnings are retained in the report's `run.warnings` array.
Reports saved with `--save-path` are JSON, and `--silent` suppresses successful console
output without suppressing saved run metadata. `--no-refresh` uses the cached report
and its run metadata when available; on a cache miss it generates a report. Automation
commands (`--sweep`, `tags`, `branches`, `remotes`, `contains`, `prune`) emit JSON and
accept `--minified` for compact output.

The report exits `1` when any repository in it (submodules and linked worktrees included) has:

| Finding | Exit |
|---------|------|
| Pending changes, unpushed commits or behind its remote (the repository itself) | `1` |
| An unhealthy submodule (uninitialized, wrong ref, missing from the index or `.gitmodules`, behind upstream) | `1` |
| A refresh that failed, or a submodule with no remote default branch to compare against (`unknown`) | `1` |
| A `--paths` entry that does not exist or is not a git repository (`unknown`) | `1` |
| Only detached HEAD, not publish ready, stale or merged branches | `0` |

The other codes are in the [exit code reference](docs/report-schema.md#exit-codes).

Before pushing source changes, run `bash tools/ci-preflight.sh --all` to execute
the host's shared CI gates. See [local CI preflight](docs/ci-and-release.md#local-ci-preflight) for
prerequisites, targeted scopes, pinned scanner preparation and platform limits.

The complete [CLI option reference](docs/cli-options.md) is checked against parser
source and command help by the test suite.

### One desktop instance per user

GitWizardUI permits one normal desktop instance per operating-system user,
including across login sessions and launch directories. A second launch reports
`git-wizard is already running` and exits with status 1 without starting another
application window, repository scan, or Live watch. On Windows the message also
appears in a native dialog; dismiss it with OK to let the second launch exit.
On Linux and macOS the message is written to standard error. The existing window
is not automatically activated. Closing the first instance allows a new launch.

Elevated broker and Windows Defender child modes bypass this desktop guard.
The CLI remains independent: this rule does not change its discovery, snapshot,
or watch behavior. The desktop mutex does not prove ownership of an MFT cache
slot; normal library opens may still use a private block when another process
owns that slot.

Windows Defender exclusion setup (`--setup-defender` and **Configure Windows Defender**)
is unavailable on managed machines where Windows Defender is not the active antivirus
(for example, when another endpoint protection product is active). The CLI refuses with
an explanation on stderr and exit `1` without elevating; the desktop hides the button.

### Windows discovery scope and caching

Windows discovery uses GitWizard-owned persistent index blocks below
`GetLocalFilesPath()/mft-index/blocks` (normally `~/.GitWizard/mft-index/blocks`).
Every index stores every name. MFTLib stamps the `GWMI` application cache tag,
version 3, and independently validates the scan shape derived from row-shaping
options. A tag or shape mismatch is declined by a snapshot open and triggers a
cold scan for a normal open. Cached blocks are not migrated; a library format
change can also require a cold scan. GitWizard applies repository scope, ignore,
hidden-directory, and temporary-directory policy when admitting candidates.

MFT metadata covers every record and name across each selected volume,
potentially including other users' directory names. Search, ignore, hidden-directory and
temporary-directory settings filter repository candidates after collection; they do not
restrict MFT metadata written to the index. Directory walks apply pruning before descending
into ignored, hidden, temporary, and `.git` subtrees. A process running as your user can read these mapped or backing blocks. MFTLib
protects the supplied cache directory and owns cache validation and locking.

A normal open can reuse a cached block. A concurrent normal open that cannot own its canonical
slot scans into a private delete-on-close block without modifying that canonical block.
Snapshot opening is an explicit session API cache mode (`CacheMode.ExistingOnly`): it does not
launch the broker, scan, or start watching. Missing, incompatible, in-use, offline and
producer-unavailable outcomes remain visible; they are not evidence of an empty repository
inventory. Cache opening and inspection can create lock files and perform library-managed
housekeeping; snapshot means no scan or watch, not a filesystem read-only promise.

A snapshot can be stale. `ScanTimestamp` describes the block's scan age, not a catch-up
completion time. A valid snapshot can retain a lost journal checkpoint; it remains queryable
but cannot resume that checkpoint until an explicit rescan. Later watch or rescan work connects
lazily through the session's owned broker holder. Disposal stops and disposes the index before
detaching broker events and closing the client, including a client first created after opening.

To clear persistent index blocks, run `git-wizard --clear-index-cache`, or open
the desktop sidebar's **Index Cache** section and click **Clear Index Cache**.
The command exits after maintenance and takes precedence over other maintenance,
report and watch flags; it does not scan, request elevation, rebuild a report,
or restart Live. Help/version and invalid arguments are still handled first.

The clear covers the current policy directory. Unknown layouts and linked
directories are not traversed. Each canonical block reports its drive, volume serial, path and
`Deleted`, `InUse`, or `Failed` outcome. Busy blocks remain while other drives
are attempted. Failure reasons are shown; CLI exit status is 1 for incomplete
maintenance and 0 for success, including an empty cache. Results are printed
even with `--silent`.

The result includes a new MFTLib `InspectCached` inventory after clearing.
Desktop **Inspect Index Cache** shows the same text as `--index-cache-status` and the Index Cache Status window.
Both deletion results and inventory are point-in-time observations: a different
process can recreate a cache block immediately after deletion.

Clearing never stops Live or releases prepared discovery owners. Stop Live and
close index-owning instances before retrying an `InUse` result. MFTLib owns
locking and deletion; persistent `.lock` siblings, policy directories, retired
siblings and unrelated files remain. Do not manually delete the lock files.
**Clear Cache** / `--clear-cache` clears only the report and repository list files.
**Delete All Local Files** refuses while the `mft-index` subtree exists,
including after successful block clearing. Configuration and report/list files
are not removed by **Clear Index Cache**. Recursive discovery on Linux and with
`--no-mft` walks the root into an uncached index on every run.

`git-wizard --index-cache-status` reports the current Windows index cache directory, requested and stored cache tags, volume serial, size, directory-entry last-write time and age, validation and availability, then exits without discovery or elevation. Active sessions also report the observed producer and MFT-unavailability reason; an unreported serial prints `unavailable`. Linux and other platforms report that this cache is not applicable. Do not combine the status flag with cache deletion flags. Exit 0 means inspection succeeded, including invalid or busy blocks; exit 1 means inspection failed, and exit 2 means the arguments were invalid.

The desktop **Index Cache Status** window provides the same read-only observation and can additionally identify backing owned by its active session. Refresh status updates the observation and age. Inspection can create persistent `.lock` siblings. Availability is point-in-time, not a reservation; an in-use slot does not expose its holder's PID, name, user, or whether it is CLI or UI. Directory-entry last-write time is not the scan timestamp or last successful catch-up. A normal concurrent open may cold-scan into a private block, while a cache-only open refuses with `InUse`.

`DuplicateNames` and `Largest` are inapplicable to repository discovery: discovery does not
group arbitrary duplicate names or rank file sizes. Querying `HEAD` does not change the
`.git`-based candidate-selection rules.

### Discovery sources, outcomes, and ownership

Every entry point (CLI report/scan/tags/branches, `--watch`, desktop refresh, and Live) runs
through one discovery coordinator. Each search root is an index view. MFTLib selects MFT
or directory walking under `Automatic`, and reports its producer and fallback reason.
`--no-mft` selects `WalkOnly`, without elevation or journal watch; it is the way to walk
without UAC. A declined or unavailable elevation never selects a walk: discovery is
unusable. MFTLib's own Automatic open can walk for other eligibility reasons, such as a
non-NTFS volume; mid-scan errors remain failures. Bare repositories are found through `HEAD`
markers and validated by
their `objects` and `refs` layout; internal
`.git` directories and unrelated `HEAD` files are never classified as repositories.

An ordinary (non-watch) refresh reuses `repositories.txt` when the command flags allow it. On
a list miss, Windows discovery first opens a cache-only snapshot, which needs no elevation,
and labels its scan age; a snapshot can be stale, so it is never treated as current. A root
whose cache is missing or rejected (tag or shape mismatch) is then rescanned, and that scan
launches the elevated broker and prompts for UAC. The fleet-wide inventory commands
(`branches`, `tags`, `remotes`, `contains`, and `prune`) always bring cached indexes current
via USN journal catch-up (rescanning any root that cannot catch up) rather than answering from
a stale snapshot. On Windows, an unelevated run of these commands raises one UAC elevation
prompt to catch the index up; declining it makes the command fail (exit `3`, or `5` for
read-only runs when another root succeeded) with no answer from the stale cache. Pass
`--no-mft` to walk without elevation. An explicit rebuild
(CLI `--rebuild-repo-list`, desktop Shift+Refresh) requires a fresh scan and never silently
reuses an old snapshot. Live and `--watch` always reconcile repository membership against the
exact session they watch, replaying journal changes captured during arming, so repositories
created since the last list write enter the inventory even when they produce no later edits.
One Windows index session flows from discovery to the report to the view model to Live; a
prepared owner that is disposed, faulted, or drive-mismatched is disposed and replaced, never
reused.

Each discovery reports one of four outcomes. Complete-empty clears `repositories.txt` and
publishes an empty report. Complete-nonempty publishes normally. Unusable preserves the
previous list and published report, exits the CLI nonzero, and surfaces a UI error, with no
automatic crawl or second elevation attempt. Partial reports the failed drives, keeps
watching healthy ones, and retains cached entries for failed or unobserved scope when
reconciling the list; a partial zero-result is never globally empty. A full-inventory CLI
report or `prune --apply` run whose discovery cannot publish a full inventory exits `3`;
read-only inventory verbs (`--sweep`, `tags`, `branches`, `remotes`, `contains`, dry-run
`prune`) and `--scan-only` can report a partial discovery with exit `5` instead. When
discovery is unusable, those inventory verbs exit `3` and `--scan-only` exits `1`
(see [the report schema](docs/report-schema.md#exit-codes)); explicit
`--paths` runs are unaffected. On Linux, Live and `--watch` install fanotify marks before one recursive
discovery pass per start, then consume queued events; that per-start crawl adds
filesystem-scan latency and uses no MFT cache.

### Hidden directories

Discovery (MFT and recursive) and Live monitoring include directories whose name
starts with `.` or that carry the Windows Hidden attribute by default, so clones under dot-directories such as `~/.agents`
are found. Set `"skipHiddenDirectories": true` in
`~/.GitWizard/config.json` (or enable **Skip hidden directories** in Settings) to skip
them again. Explicit ignored paths and the temp-directory exclusion apply either way,
and a `.git` marker itself is always recognized.

### Temp directories

Discovery (MFT and recursive) and Live monitoring ignore temp directories by default: every
profile's `AppData\Local\Temp` on Windows (any `<drive>:\Users\<name>\AppData\Local\Temp`), the
process's own `%TEMP%`/`%TMP%`, and `/tmp` plus `$TMPDIR` on Linux. CI agents and test suites
create hundreds of short-lived repositories there; tracking them floods the log with refresh
errors for repositories that no longer exist. Set `"includeTempDirectories": true` in
`~/.GitWizard/config.json` (or enable **Include temp directories** in Settings) to include
them again. Explicit ignored paths always apply, and a search path configured inside a temp
directory opts that subtree back in. A repository whose directory vanishes before its refresh
runs is logged at Debug instead of Error.

### Network mounts

A directory walk (every scan on macOS and Linux, and the non-MFT scan on Windows) does not
enter a network share mounted below a search path, because reading a share's whole tree over the
network can keep a scan from finishing. To scan a share, add it, or a directory inside it, as a
search path; shares mounted inside that one are then walked too. Local mounts are always walked.

### Windows folder names ending in a period or a space

On Windows, git-wizard refuses a path in which a folder name ends in a period or a space, because
Windows path handling resolves such a name to the sibling without the trailing character. Discovery,
the saved list and Live skip the path and log a warning; a submodule declared with such a path is
reported as unknown. `--paths`, `--merge` and `check` print the reason and exit `2`; that includes a
space left before a comma in a `--paths` list.

### Live monitoring

CLI `--watch` arms the platform source first (the Windows index session, or Linux fanotify
marks), then reconciles repository membership against the exact session it watches.
Partial discovery can update an existing `repositories.txt` while retaining entries
in incompletely observed scope. Cached repositories retained
outside the configured search roots stay in scope, including their drives. Repositories
created since the previous cache write are therefore tracked without a rename, and journal
changes captured during arming are delivered after membership is ready instead of being
dropped. Discovery respects the configured ignore, hidden-directory and temp-directory
policies. This adds startup latency at each CLI watch start; it does not
launch an additional MFT broker or elevation prompt. An empty discovery clears the
repository-list cache and the CLI reports that there is nothing to watch; an unusable
discovery preserves the previous list and exits nonzero.

On Linux, fanotify marks need root. `git-wizard --watch` relaunches itself through `sudo`
when it is not root. GitWizardUI started without root shows one polkit (pkexec)
authentication dialog when Live is clicked; after authentication a windowless copy of
GitWizardUI runs as root and exits when Live stops or the window closes. Stopping Live or
closing the window while the dialog is still open ends pkexec and closes the dialog, provided
GitWizardUI could acquire a process identity for it (the normal case); without one nothing is
signalled, the dialog stays until it is dismissed or answered, and the app still reports Live
stopped. A polkit
authentication agent must be running in the desktop session; there is no terminal prompt.
Exit 126 means the dialog was cancelled. Exit 127 can mean the dialog was cancelled,
authorization failed, or no agent is available. In each case, or if pkexec is missing,
Live stays off until clicked again. GitWizardUI started as `dotnet GitWizardUI.dll`
cannot elevate; start the GitWizardUI executable. GitWizardUI started as root watches without
a prompt.

On hosts using `pam_faillock`, dismissing the dialog or stopping Live while the prompt
is open can count as a failed authentication. Repeated attempts can lock the account
out of other password checks too. Use a test account for repeated cancellation tests
rather than accumulating failures on your regular account.

The root helper watches the directories the desktop names (search roots and tracked
repositories) and reports only change paths at or under them, or directly beside them. It
is the GitWizardUI executable at its own path. To prevent a program running as the user from
replacing what the password prompt elevates, root must control the executable and its entire
resolution path, including every parent directory and any symbolic links.

The helper writes no GitWizard configuration, cache or logs to disk. Before the helper starts,
.NET extracts the published Linux executable's native libraries under root's
`$HOME/.net/GitWizardUI/<bundle-id>/`. If `DOTNET_BUNDLE_EXTRACT_BASE_DIR` is set in the
helper's environment, it replaces `$HOME/.net`. The extracted libraries remain after Live stops.

`--watch` prints one `ready:` line when the run is ready and never a second one for the same run:

```
ready: mode=<journal|marks|pump> caught-up=<V[,V...]|-> excluded=<V=<json-string>[,V=<json-string>...]|->
```

`mode=journal` (Windows) means every requested NTFS drive either applied the USN journal backlog
present when its watch armed or is listed under `excluded=` with a reason, and at least one drive
caught up. `mode=marks` (Linux) means the fanotify marks are installed, startup discovery finished
and the event pump is active; fanotify has no historical backlog, so no catch-up fence is claimed.
Reasons are JSON string literals (quotes appear as `\u0022`). `V` is a drive letter on Windows and a
root path on Linux. Total failure, an empty usable drive set, cancellation and source death print no
`ready:` line. With `-v`, every watch line is prefixed with an ISO-8601 UTC timestamp
(`2026-09-23T12:00:00.000Z changed: C:\repo`), and the stream also carries
`startup: <opening|requesting-elevation|broker-connected|scanning <V>|catching-up|discovering|reconciling>`
and `drive: <V> state=<catching-up|caught-up|excluded> origin=<warm|cold|unknown> [reason=<json-string>]`
lines. While the startup buffer reconciles, `startup: reconciling <probed>/<total>` repeats every 50,000 probed paths, so a large journal backlog shows progress. `changed: <root>` means a tracked repository saw activity other than transient git lock files: an entry under its `.git` directory whose name ends in `.lock` is never reported, while a `.lock` file in the working tree is. With `-v`, each `changed:` event also logs `first triggering path <path>` to the verbose log. Without `-v`, `changed:`, `created:` and `deleted:` payloads are unchanged. The broker child
process is diagnostic information only; `ready:` is the readiness evidence.

#### Windows watch recovery and journal hints

On Windows, Live handles single-drive watch recovery and USN journal checkpoint-loss hints per drive.

- Discovery and the transfer into Live share one UAC prompt when the prepared index is reusable.
- When one drive's watch fails, MFTLib rescans that drive and restarts its watch by itself; the drive shows as catching up until it is live again, and nothing is reported unless that recovery fails.
- A drive whose recovery fails, or whose broker channel is lost, is reported while healthy drives stay live.
- A repository created under a configured search path while Live runs is discovered and tracked from that point on; Live does not need a restart for it.
- If a drive's cached index checkpoint fell out of the USN journal, Live shows a hint for that drive: a journal of at least the named size would have avoided this rescan, alongside the maximum size when the loss was detected.
- The named size is a lower bound, rounded up to the journal's allocation unit plus one more unit of margin.
- When that size is too large to represent, the hint reports the rescan without naming a size.
- Windows keeps no journal larger than 4 GiB. When more than that was needed, the hint names no size, says that 4 GB is too little to have avoided the rescan, and no enlargement is offered.
- When the journal was recreated (different journal id), the hint says so and offers no size.
- The same hint also appears the moment a running watch fails because the journal moved past the position the watch had reached, or when a scan's journal catch-up was lost because the journal moved on while the scan ran.
- While such a drive recovers, live updates for that drive pause, and its index keeps answering queries.
- The hint follows the drive's current recovery state: it says the rescan is in progress while the drive recovers, that the rescan completed once the watch has caught up, to rescan the drive when automatic recovery stopped, and makes no claim about recovery when the state is unknown.
- A hint from a faulted watch replaces the drive's earlier one, while a watch that fails for any other reason leaves it as it was.
- If Live ends because no drives remain watchable, the hints stay on screen.
- CLI `--watch` prints each drive's hint at startup and again when it changes.
- A cache-only block whose checkpoint the journal no longer holds is rescanned before its drive is watched, and a drive that was already scanned at open is not scanned a second time.
- MFTLib stops retrying a drive after three consecutive catch-up losses; that drive is then shown as excluded.
- Nothing is resized automatically.

While Live is running, Settings shows an **Enlarge** button next to each drive hint, enabled where a larger journal within MFTLib's recommended maximum (the smaller of 4 GiB and 5 percent of the volume size, rounded down to a multiple of 1 MiB and queried without elevation) would help and otherwise disabled with the reason beside it. By default **Enlarge** clamps requests above that cap to the recommended maximum; when the needed size exceeds the recommended maximum but not 4 GiB, Settings also shows **Enlarge to needed size** to apply the full target explicitly. Enlarging uses the existing
elevated broker session without another broker or UAC prompt, rechecks the current size, and
refuses before elevating when the journal already meets the effective target. The warning text states the needed size and the recommended maximum; the result message states the needed size and the before/after sizes read back from Windows in bytes;
NTFS may round the stored maximum, and if Windows accepts the request while keeping the existing maximum, Settings reports the kept size and disables **Enlarge** with the reason rather than claiming the size was applied. If Windows grows the journal by less than was requested, Settings reports the size it kept and disables both **Enlarge** actions; the hint is resolved only when the kept size reaches the needed size. **Do not warn again** saves the volume serial in
`config.json` under `ignoredJournalWarnings`, so the preference follows the volume rather than
its drive letter.
Re-arming refreshes each drive's hint. Stopping Live releases its resources;
restarting can require a new scan and elevation prompt. Linux fanotify monitoring is unchanged.

#### Index capacity warnings and readiness display

If a drive's index block cannot store a journal change even after growing, Live keeps watching the drive and shows an orange `Index on <drive>:` warning naming what could not be stored; searches of that drive can miss that change until it is rescanned. Settings shows the warning with a **Rescan** button, which restarts Live: every Live start rescans each such drive before watching it, and the warning clears once a rescan of the drive has completed. CLI `--watch` prints the warning once with the same remedy, `Restart git-wizard --watch to rescan <drive>:.`, and never prompts. **Do not warn again** does not apply to this warning.

The green Live state still means "the pump started". Startup phases remain beside the Live button. The toolbar reserves one nonwrapping readiness line, for example `Ready (journal): C, D`; excluded drives are named in the summary, and later exclusions update that display without another readiness event. Hover over the readiness line or open **Index Cache Status** for each drive's `catching up`, `caught up`, or `excluded` state, its `warm`, `cold`, or `unknown` origin, and any exclusion/failure reason. Both detail views use the same live rows and update as states change. There are no per-drive entries in the toolbar, including during failures. Stopping Live clears the readiness details. A failed watch can leave its index queryable. The readiness tooltip and Index Cache Status window list recent watch transitions separately from current volume readiness. Faulted and Recovering are retained as separate observations even when recovery is immediate. The list retains up to 64 observations for 30 seconds and clears on an explicit Live stop or a new run. It is in-memory only and is not part of report.json.

### Fetch before reporting

Ahead and behind counts compare against remote-tracking refs, so they are only as fresh as the last fetch. Ask the report to fetch first:

```bash
git-wizard --paths /work/product --fetch
```

`--fetch` runs `git fetch --all` in every surveyed repository, in its linked worktrees' submodules and in every initialized submodule, recursively. Fetching only the superproject is not enough: git's on-demand recursion skips a submodule whose remote moved while the recorded pointer did not. The command line's fetch does not wait for credentials: git's terminal prompt is off (`GIT_TERMINAL_PROMPT=0`), Git Credential Manager shows no dialog (`GCM_INTERACTIVE=never`), and OpenSSH runs with `-o BatchMode=yes`, so it asks for no password, passphrase or host key confirmation (and does not call `SSH_ASKPASS` itself). Stored credentials, ssh agents and an askpass program you configured for git (`GIT_ASKPASS`, `core.askPass`, `SSH_ASKPASS`) still supply credentials; an askpass program that opens a window can therefore still wait out the timeout. An ssh client set through `GIT_SSH`, or one that is not OpenSSH, is run as configured. The desktop's fetch is unchanged and may prompt. The fetch never prunes: your remote-tracking refs stay as `git fetch` leaves them, and your own `fetch.prune` / `remote.<name>.prune` settings apply. So that a kept ref does not pass for a branch the remote still has, `--fetch` then asks each remote which tracked branches are gone (`git remote prune --dry-run`, one more round trip per remote) and ignores those refs: commits reachable only from them are counted as local-only, `IsHeadOnRemote` and `IsPublishReady` are false, and a deleted default or upstream branch is not compared against. Remotes that `git fetch --all` skips (`skipFetchAll`) are not asked. If the question cannot be answered, the entry records a fetch failure. A fetch that fails or times out (60 seconds) is recorded as that entry's `RefreshError`, shown in the text report as `<path>: unknown (refresh failed: Fetch failed: ...)` (a submodule or linked worktree is named after its repository, as `<path>: submodule <subpath>: ...` or `<path>: worktree <worktree>: ...`), and leaves the entry's `LastFetchTime` unchanged. The desktop's **Fetch and Refresh** uses the same code.

Without `--fetch`, no remote is asked: a remote-tracking ref counts as pushed even if its branch has been deleted on the remote since, and `LastFetchTime` does not say that deletions were checked. With or without `--fetch`, the text report states how old the oldest comparison is (`Last fetch: oldest 40 days ago (<path>)`), counts entries git has no record of fetching as unknown, and names submodules behind their upstream. The times come from git's `FETCH_HEAD`, so a fetch you ran yourself counts.

### Is this checkout ready to ship?

```bash
git-wizard check /work/product
```

`check` fetches the checkout and its submodules, then prints `ready`, `not ready` or `unknown` with the reasons. It exits 0 only when ready, so a release script can use it as a gate. It does not touch the cached report. See [CLI options](docs/cli-options.md#ready-to-ship-check) for the rule.

### Machine-readable safety sweep

Use the focused sweep mode before travel, migration, or machine maintenance:

```bash
git-wizard --sweep --minified
git-wizard --sweep --paths /work/repo-a,/work/repo-b
```

It emits stable JSON containing each repository path, dirty tracked files, local branches with commits absent from all local remote-tracking refs, the number of detached HEAD commits absent from them, and stash count. A bare repository has no dirty files but still reports the rest. Without `--paths`, every sweep performs fresh discovery under the configured search paths and replaces `repositories.txt` on complete discovery; it does not reuse the cached repository list or a stale index snapshot. Each discovered repository is followed to its linked worktrees and initialized submodule checkouts, recursively, so they are inspected even where discovery does not list them. Under a drive root search path, discovery finds no `.git` files, so a linked worktree there is inspected only when its main repository is also discovered; one whose main repository is outside the search paths is not reported. With `--paths`, only the supplied repositories are inspected. The sweep does not modify repositories or fetch, so remote-tracking freshness depends on the machine's last fetch. Ordinary reports retain their repository-list and snapshot cache behavior; sweep discovery remains fresh. See [the sweep schema](docs/report-schema.md#repository-sweep-output---sweep) and the agent workflow in [skills/using-git-wizard](skills/using-git-wizard/SKILL.md).

### Fleet-wide tag and branch inventory

Scan every clone on the machine (including submodule checkouts and nested worktrees) under the configured search paths and ignored paths:

```bash
# Find clones, worktrees, submodules and module directories by remote URL
git-wizard remotes --match '*/old-namespace/*'
git-wizard remotes --match 'forge[.]example/.*/retired' --regex

# Prove which local object stores hold commits and which local branches reach them
git-wizard contains 0123456789abcdef0123456789abcdef01234567 main

# Inventory matching tags and verify whether they still exist on any remote
git-wizard tags -m 'archive/*'

# Inventory local branches divergent from default or base branch, with unique-commit counts
git-wizard branches --not-merged main

# List unmerged, unpushed feature branches and stashes relative to each repo's base branch
# (for a complete pre-wipe audit including dirty files and repos with no remote, use git-wizard --sweep)
git-wizard branches --local-only

# List branches and stashes whose changes are already in the default branch (dry run), then delete merged branches and drop merged stashes
git-wizard prune
git-wizard prune --apply

# Restore a dropped stash from the restore command prune printed; the SHA stays reachable from
# refs/git-wizard/stash-dropped/<sha> until the next prune --apply, even after git gc
git -C /path/to/repo stash store -m 'On main: wip' <sha>
```

#### Example: Reap tag fleet-wide and prove nothing is left

```bash
# 1. Identify all clones holding the tag and whether remotes still have it
git-wizard tags -m 'archive/2026-01'

# 2. In each clone holding the tag, delete it locally (and on remote if needed)
git-wizard tags -m 'archive/2026-01' | jq -r '.Repositories[].Path' | while read -r repo; do
    git -C "$repo" tag -d archive/2026-01
done

# 3. Prove zero occurrences remain across all repositories and submodules
git-wizard tags -m 'archive/2026-01' --minified
# Output: {"SchemaVersion":"1.0","MatchPattern":"archive/2026-01","Repositories":[]}
```

`remotes` and `contains` are read-only and never fetch. Remote output includes the current branch and tracked-only dirty state. `contains` checks object presence before walking branches and groups linked worktrees into one result with `SharedBy`. With complete discovery and no save failure, an absent revision is a successful result with an empty repository list unless there were inspection errors to report.

See the [inventory schemas](docs/report-schema.md#tag-inventory-output-tags), including [remote](docs/report-schema.md#remote-inventory-output-remotes) and [commit containment](docs/report-schema.md#commit-containment-output-contains), for JSON details.

### Preview a PR build

`/preview` on a git-wizard PR builds and publishes the desktop app for Windows or Linux; `scripts/run-preview.ps1` / `scripts/run-preview.sh` download and launch a published preview. Set `GITEA_BASE_URL` to the Gitea origin before running either launcher. See [CI infrastructure -> Preview builds](docs/ci-and-release.md#preview-builds).

## Projects

| Project | Description |
|---------|-------------|
| **GitWizard/** | Core class library (cross-platform) |
| **git-wizard/** | CLI tool |
| **GitWizardUI/** | Avalonia desktop app (Windows, macOS, Linux); view models under `ViewModels/` |
| **skills/** | Agent skills published in this source repository, one directory per skill |

## License

See [LICENSE](LICENSE.txt) for details.

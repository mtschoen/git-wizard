# GitWizard Report JSON Schema

**Current version:** `2.1`

The `SchemaVersion` field at the top of every report indicates the schema version. Breaking changes increment this value.

## Version history

- **2.1** - Behind-remote detection. Added repository `BehindRemoteCount` / `AheadOfRemoteCount` (the checked-out branch vs its upstream), `LastFetchTime`, and `IsPublishReady`. `SubmoduleHealthInfo.Status` value `6` (`UpstreamUnknown`) was added within 2.1; no field changed. Repository `RemoteDefaultBranch`, `ContainsRemoteDefaultBranch` and `IsHeadOnRemote` were added within 2.1, and `IsPublishReady` now requires them; a report written without them reads as not publish-ready until refreshed.
- **2.0** - Per-branch divergence. Added repository `Branches` (`BranchInfo[]`) and top-level `BranchScope`, plus repository `DefaultBranch`, `MatchingBranchName`, and `SizeOnDisk`.
- **1.1** - `NumberOfPendingChanges` counts untracked + added + renamed files (matches `HasPendingChanges`); added `LocalCommitCount`.
- **1.0** - Initial schema.

## JSON serialization note

The report is written with `System.Text.Json`'s `DefaultIgnoreCondition = WhenWritingDefault`. **Numeric fields equal to `0`, boolean fields equal to `false`, and reference fields equal to `null` are omitted from the JSON output** (with the exception of `run` counters, which are always serialized). Consumers should treat absent fields as their default value (`0`/`false`/`null`), not as "unknown". Every non-nullable field documented below is guaranteed to be present *in spirit* - the serializer may simply elide it. (Empty non-null collections are still written, e.g. `[]`.)

### Discovery resources are not report data

The packed-index port changes how repositories are found; report schema remains **2.1** and
Git metadata ownership and the fields below are unchanged. Git repository inspection still
supplies status, branches, remotes, and commits.

`DiscoveryIndex` is non-serialized, borrowed `FileIndexSet` query access while the report owns its
`MftIndexSession`. Neither `DiscoveryIndex` nor that resource owner is ever serialized. The
single owner can transfer from discovery result to report to view model to
`IndexVolumeChangeSource`, which disposes it when finished. Detaching clears the previous
holder; a holder that does not transfer the owner disposes it.

Persistent index blocks are independent of `repositories.txt` and `report.json`. Report schema
remains 2.1; the discovery index, session owner, and drive-status snapshots are not serialized
into report data. Saving a report persists Git report data, never the discovery index or its
broker resources.

## Concurrency

The report file has **no lockfile**. Writes are atomic at the file level - the CLI's
`--merge` flag (and the underlying `GitWizardReport.MergeIntoFileAsync`) writes to a temp file in
the same directory and renames it over the destination, so a concurrent reader always sees
either the complete old file or the complete new file, never a half-written one.

`SaveAsync` builds the whole JSON tree before it opens a
file. Each top-level repository is serialized on its own under the same refresh gate its `Refresh`
holds, so a concurrent refresh of that repository (including submodule and worktree refreshes driven
through it) cannot tear or fail the read, and no gate is held during file I/O; a `Refresh` called
directly on a child `Submodules` or `Worktrees` instance takes only the child's gate and is not
serialized against a parent report save. It lets serializer and I/O failures reach the caller
instead of logging them. A serializer failure leaves the previous file untouched. The write is atomic
(same-directory temp file, then an overwriting rename), so a write failure leaves the destination
untouched; the temp file is removed on a best-effort basis, logging any cleanup failure.

There is **no protection against concurrent writers**, however. If two callers refresh
**disjoint** sets of repos at the same time (e.g. projdash issuing a targeted `--merge` for
a freshly-cloned repo while a full rescan is also in flight), each one reads the report,
applies its own changes to that snapshot, and writes the whole file back. **Last writer
wins for the file as a whole** - the later write replaces the file produced by the earlier
write, so the earlier writer's entries can be lost even though the two callers touched
different repos. This is an accepted trade-off: the merge use case (projdash filling in a
cache miss) is low-frequency and self-correcting on the next full scan, and a lockfile would
add cross-process coordination complexity for little benefit. Callers that need a guaranteed
merge of disjoint updates must serialize their writes externally.

A targeted merge (`MergeIntoFileAsync`, `--merge`) creates the report when the file
is missing. When an existing file contains malformed JSON, the parse failure is logged and the merge
restarts from an empty report; syntactically valid JSON whose root is not an object (for example,
`[1,2]`) also restarts from an empty report without logging. Any other failure to read an existing
report, such as a sharing violation or denied access, reaches the caller and leaves the file
untouched; the merge never publishes over a report it could not read.

## Top-level fields

| Field | Type | Description |
|-------|------|-------------|
| `SchemaVersion` | `string` | Schema version (currently `"2.1"`) |
| `BranchScope` | `string` | How each repo's `Branches` list was filtered: `"actionable"` (default) or `"all"` (with `--all-branches`). Absent on reports written before 2.0. |
| `SearchPaths` | `string[]` | Configured search paths |
| `IgnoredPaths` | `string[]` | Configured ignored paths |
| `IncludeTempDirectories` | `bool` | Whether this report's scan included temp directories. Absent when unset (the default: excluded). |
| `SkipHiddenDirectories` | `bool` | Whether discovery is configured to skip directories starting with `.` or carrying the Windows Hidden attribute. Absent when unset (the default: included). Explicit `--paths` bypass discovery. |
| `Repositories` | `object` | Map of repo path to repository object |
| `DeletedPaths` | `string[]` | Repo paths removed from the cache during the last refresh (no longer on disk). Usually empty/absent. |
| `NonRepositoryPaths` | `string[]` | Existing candidates confirmed not to be Git repositories and pruned from `Repositories` during the last refresh. |
| `NonRepositoryProbes` | `object` | Bounded non-repository probe memory keyed by normalized full path; see below. |
| `run` | `object` | Run execution metadata (callback counts and warnings); see below |

### Non-repository probe memory

`NonRepositoryProbes` lets a rebuilt report skip an unchanged non-repository directory instead of probing it on every run. Each key is a normalized full path. Each value contains `LastWriteTimeUtc`, the directory's UTC last-write time when it was probed, `LastUsedUtc`, the UTC time of the most recent match or record, and `PolicyVersion` (`2`), which identifies the current non-repository-only classification policy.

Only paths where no Git repository is discovered (`Repository.IsValid` returns `false`) are pruned into `NonRepositoryPaths` and remembered in `NonRepositoryProbes`. Recognized repositories that LibGit2Sharp cannot inspect remain in `Repositories` with no status or partial status and a `RefreshError`, and are never added to `NonRepositoryProbes`: unsupported repository formats such as `reftable` (`extensions.refstorage`) and SHA-256 object storage (`unknown object format 'sha256'`) report a plain-language unsupported-format `RefreshError` and a single-line warning, while unreadable indexes (`failed to read index`), missing Git objects (`NotFoundException`), ownership-blocked repositories, programming errors, transient failures, and cancellation are retried on subsequent refreshes.

A candidate is skipped only while its `PolicyVersion` matches the current policy and its current directory last-write time equals the stored value. Entries persisted under an older policy (missing or mismatched `PolicyVersion`) or with a changed write time are invalidated and re-probed, a non-pruned refresh outcome removes any stale entry, and a missing directory removes the entry. The cache retains at most 4096 entries and evicts the least recently used entry beyond that bound. This is additive cache data within schema 2.1, not a schema change.

### Ownership-blocked repositories

A repository rejected by Git's ownership check remains in `Repositories` with `RefreshError` set to `ownership-blocked: needs safe.directory`. This distinct status appears in the existing desktop error state, tooltip, and error log. Each refresh probes the repository again and emits one single-line warning without a stack trace. GitWizard never changes the user's Git configuration or `safe.directory` entries.

## Repository object

| Field | Type | Nullable | Description |
|-------|------|----------|-------------|
| `WorkingDirectory` | `string` | yes | Absolute path to repo working directory |
| `CurrentBranch` | `string` | yes | Current branch name |
| `IsDetachedHead` | `bool` | no | Whether HEAD is detached |
| `HasPendingChanges` | `bool` | no | Whether the index or working tree has uncommitted changes. Split indexes, repositories at or above 70,000 tracked index entries and repositories routed by previous status timing use Git CLI status. Ordinary indexes fall back to LibGit2Sharp if CLI status fails. |
| `NumberOfPendingChanges` | `int` | no | Sum of modified + staged + removed + added + untracked + renamed groups, including deleted tracked files whether or not the deletion is staged. A file changed in both index and working tree counts twice. Conflicts and type changes can be dirty with a count of zero. |
| `IsWorktree` | `bool` | no | Whether this is a linked worktree (its git directory shares another one), set on its top-level entry as well as under the main repository's `Worktrees`. See [Linked worktrees](#linked-worktrees). |
| `LocalOnlyCommits` | `bool` | no | Whether any local branch or HEAD (detached included) has unpushed commits, that is, `LocalCommitCount` is above 0 |
| `LocalCommitCount` | `int` | no | Count of unique commits reachable from any local branch or from HEAD and not from any remote-tracking branch (counted once across all of them in a single walk, so commits made on a detached HEAD count even when no branch contains them; with no remote-tracking branches, every commit reachable from a local branch or HEAD counts). Tags are not remote-tracking refs, so a detached HEAD at a tagged commit that is on no remote branch counts. |
| `LastCommitDate` | `string` (ISO 8601) | yes | Timestamp of most recent commit on HEAD |
| `DaysSinceLastCommit` | `int` | yes | Days since last commit (computed at refresh time) |
| `DefaultBranch` | `string` | yes | The repo's default branch name (e.g. `main`); the divergence baseline for `Branches` |
| `MatchingBranchName` | `string` | yes | When HEAD is detached, a local branch whose tip matches HEAD (offer to check out); else null |
| `Branches` | `BranchInfo[]` | yes | Local branches and their divergence from `DefaultBranch`. Filtered to "actionable" branches unless `BranchScope` is `"all"`. Null when none qualify. |
| `BranchDivergenceCache` | `BranchDivergenceCacheEntry[]` | yes | Optional cache of per-branch divergence and cheap-merge results from the last refresh, keyed by `(BranchTipSha, ComparisonTipSha, BaseTipSha)` and pruned on every refresh to the current local branches. Null/absent when no local branches were evaluated or when the repository is shallow. Nested `Worktrees` entries that reuse the shared branch pass omit this cache; the parent entry holds it. |
| `StashCount` | `int` | no | Number of stashes. 0, like `MergedStashCount`, on a linked worktree (stashes are shared with, and counted on, the main repository). |
| `MergedStashCount` | `int` | no | Stashes whose every change is already on the base branch (content tier), so safe to drop. |
| `LocalOnlyBranchCount` | `int` | no | Local branches with commits on no remote-tracking ref that are not merged into the base branch. 0 when local-commit counting was skipped (`--no-local-commit-count`). |
| `OldestLocalOnlyBranchDate` | `string` (ISO 8601) | yes | Tip author date of the oldest branch counted in `LocalOnlyBranchCount`. |
| `BehindRemoteCount` | `int` | no | Commits on the checked-out branch's **upstream remote-tracking branch** not reachable from the checked-out branch - how far behind the remote this checkout is. 0 when there is no upstream or HEAD is detached. See disambiguation note below. |
| `AheadOfRemoteCount` | `int` | no | Commits on the checked-out branch not reachable from its upstream - unpushed commits on the branch actually checked out (narrower than `LocalOnlyCommits`, which considers every local branch in one walk). 0 when there is no upstream or HEAD is detached. |
| `RemoteDefaultBranch` | `string` | yes | Short name of the default branch of `origin` (else of the first remote) as the remote-tracking refs have it: the target of its `HEAD`, then its `main`, `master` or `develop`. Null when there is none; `git remote set-head origin --auto` records it for a default with another name. |
| `ContainsRemoteDefaultBranch` | `bool` | no | Whether HEAD contains the tip of the remote default branch. |
| `IsHeadOnRemote` | `bool` | no | Whether the HEAD commit is reachable from a remote-tracking ref of any remote, that is, has been pushed. A fetching refresh leaves out refs whose branch it found deleted on the remote (also for `LocalCommitCount`, `LocalOnlyBranchCount`, `RemoteDefaultBranch` and the upstream counts) without removing them, and the entry keeps that knowledge for later refreshes in the same process. A run that never fetched cannot know of a deletion, so it counts every remote-tracking ref. |
| `LastFetchTime` | `string` (ISO 8601) | yes | When remote-tracking refs were last fetched: a successful fetching refresh (`--fetch`, or the desktop's Fetch and Refresh), or the modification time of the newest non-empty `FETCH_HEAD` of the repository and its linked worktrees, which covers fetches and pulls run outside GitWizard. A failed fetch leaves the previous value. Null when neither knows of a successful fetch (a fresh clone, or the last fetch retrieved nothing), so `BehindRemoteCount`/`AheadOfRemoteCount` are of unknown age. Git also writes `FETCH_HEAD` for a fetch of a single remote or branch, and for a `--all` fetch in which only some remotes failed. |
| `IsPublishReady` | `bool` | no | `true` only when every part is proven: the checkout is clean (`!HasPendingChanges`); `ContainsRemoteDefaultBranch` and `IsHeadOnRemote` are `true`; HEAD is detached or `CurrentBranch == RemoteDefaultBranch`; the checkout is not behind its upstream (`BehindRemoteCount == 0`); and, recursively over `Submodules`, there is no `SubmoduleHealth` entry with a `Status` other than `Healthy`, every submodule has `IsHeadOnRemote` (a pointer to a commit that was never pushed is not ready) and no `RefreshError` is set here or on a submodule (a check that failed proves nothing). A repository with no remote, or whose remote default branch cannot be told, is never ready. Unpushed commits on other local branches do not count. Derived from those fields at read time (not a separately refreshed field), so it is only as current as the remote-tracking refs; check `LastFetchTime` for freshness. |
| `SizeOnDisk` | `long` (bytes) | no | Logical bytes of every file under the working directory, `.git` included (0/absent if not computed). A refresh that follows an MFT discovery takes it from the index; a repository the index cannot size completely, or a refresh that fetches, walks the directory instead |
| `RefreshTimeSeconds` | `double` | no | How long the last refresh took |
| `StatusTimeSeconds` | `double` | no | Duration of the last pending-changes status check that ran (Git CLI or LibGit2Sharp), in seconds, excluding deep-refresh index updates and failed CLI attempts before fallback. A previous value over 1 second routes small repositories to the Git CLI; the current value also feeds stale-index detection. Absent or zero on older reports. |
| `UseCliStatus` | `bool` | no | Whether pending-changes status stays routed to the Git CLI after a previous status check exceeded 1 second, keeping small repositories that become fast under the CLI from flipping back to LibGit2Sharp |
| `IndexRefreshReason` | `string` | yes | `DeadIndexLock` when the resolved Git directory's `index.lock` is older than 10 minutes; otherwise `StaleIndex` when the current status check took over 1 second and at least one stat-dirty tracked file still matches its indexed checkout content. Evaluated after both Git CLI and LibGit2Sharp status, including time-routed small repositories. Only slow repositories run `git --no-optional-locks diff-files --name-only -z --no-ext-diff --ignore-submodules=all --`, followed by in-process comparison of checkout-filtered indexed content with the working files. Fast repositories skip the evidence probe. Index-file age is irrelevant. Absent when neither condition holds or no unchanged-content evidence can be read. Detection does not refresh or write the index. |
| `RefreshError` | `string` | yes | Error message if the refresh, or one of its checks (pending changes, submodule health, branch divergence, local-only commits, remote divergence, stashes, author history), failed. The fields that check fills may then be empty or stale, so their zeros are not a clean result. A failed fetch starts it with `Fetch failed: `; the rest of the entry was still read, against remote-tracking refs no newer than before |
| `RemoteUrls` | `string[]` | no | For refreshed entries, display URLs with URI user-info removed (including after a `<transport>::` helper prefix); unparseable scheme URLs appear as `[invalid remote URL]`. SCP-style remotes such as `git@host:path` are unchanged. Desktop rename detection compares SSH URI usernames in memory only. A targeted merge preserves stored URLs in untouched entries, including any user-info in those URLs. |
| `AuthorEmails` | `string[]` | yes | Unique author emails from the first 200 commits of an unsorted walk from HEAD (ancestry order, which on a linear history follows parent links, not timestamps) |
| `RecentCommits` | `CommitInfo[]` | yes | First 10 commits of an unsorted walk from HEAD (ancestry order, which on a linear history follows parent links, not timestamps) |
| `Submodules` | `object` | yes | Map of path to repository object (null if uninitialized) |
| `HasSubmoduleIssues` | `bool` | no | `true` when `SubmoduleHealth` has at least one entry, so at least one submodule of this repository is unhealthy. Stored in the report and set at refresh. Not recursive: it ignores the `SubmoduleHealth` of nested submodules in `Submodules`. `IsPublishReady` reads `SubmoduleHealth` itself, not this field. |
| `SubmoduleHealth` | `object` | no | Map of submodule path to `SubmoduleHealthInfo` for each submodule of this repository that is not healthy. Healthy submodules have no entry; the map is empty (`{}`) when there are none or the repository is bare. Built by reconciling `.gitmodules` with the gitlinks in the index and the checked-out commits. See [SubmoduleHealthInfo object](#submodulehealthinfo-object). |
| `Worktrees` | `object` | yes | Map of path to repository object, one per linked worktree of a main repository; absent on a linked worktree. See [Linked worktrees](#linked-worktrees). |

### Linked worktrees

A linked worktree that discovery finds under a search path has its own entry in
`Repositories` and also appears under its main repository's `Worktrees`. Both are marked
`IsWorktree`, and both keys have one form: the on-disk casing, without a trailing
separator. The main repository's `Worktrees` map is the list of the repository's linked
worktrees; a linked worktree has no map of its own.

With `--no-worktrees` the refresh does not look at linked worktrees: the printed report and
a `--save-path` file have no `Worktrees` maps, and the exit code and health findings do not
cover them. The cached report (`~/.GitWizard/report.json`, also when named as `--save-path`)
and a `--merge` target outlive the run, so there each rewritten entry keeps the `Worktrees`
map already stored for it, submodules included. Such a map dates from the last run that
refreshed worktrees.

Stashes belong to the shared git directory and are counted only on the main repository
(main checkout or bare repository). When that main repository is not in the report
(for example, outside the search paths or excluded), no entry counts them. Branch fields
such as `Branches`, `LocalCommitCount` and `LocalOnlyBranchCount` also come from shared
refs, but each entry reports them, so their sum over entries can count a branch more than
once.

### `BehindDefault`/`AheadOfDefault` vs `BehindRemoteCount`/`AheadOfRemoteCount`

These two field pairs compare against different baselines and answer different questions - the
naming is easy to conflate, hence this callout:

- `BranchInfo.BehindDefault`/`AheadOfDefault` compare a **local** branch against the repository's
  **local default branch** (`main`/`master`/`develop`, whichever `ResolveDefaultBranch` picks).
  They feed branch cleanup ("is this branch safe to delete", "is it stale relative to where the
  team's mainline moved locally") and say nothing about any remote.
- `GitWizardRepository.BehindRemoteCount`/`AheadOfRemoteCount` compare the **checked-out branch**
  against **its own upstream remote-tracking branch** (`origin/<branch>` via
  `Branch.TrackedBranch`). This is the freshness/publish-safety signal: a checkout can be fully
  merged into the local default branch (`BehindDefault == 0`) while still being behind `origin`
  (`BehindRemoteCount > 0`) if the local default branch itself hasn't been fetched recently - see
  `LastFetchTime` above.

## BranchInfo object

A local branch's relationship to the repository's default branch. By default the `Branches` list is filtered to "actionable" branches (see `BranchScope`) - it is not a complete inventory unless the report was produced with `--all-branches`.

| Field | Type | Description |
|-------|------|-------------|
| `Name` | `string` | Branch short name (e.g. `feature/x`) |
| `IsMerged` | `bool` | True when `MergedBy` is set - the branch's work is already on the base branch, safe to delete |
| `MergedBy` | `string` | `ancestor` or `content` when refresh proved the branch merged into the base branch (`origin`'s default first, then local `main`/`master`/`develop`), else null. Refresh runs only these cheap tiers; `prune` and the UI's Clean button also catch rebase (`patch-id`) and squash merges. Absent on reports written before this field existed. |
| `MergedInto` | `string` | Base branch name when merged (e.g. `origin/main`; safe to delete), else null |
| `AheadOfDefault` | `int` | Commits on this branch not reachable from the default branch |
| `BehindDefault` | `int` | Commits in the default branch not reachable from this branch |
| `LastCommitDate` | `string` (ISO 8601) | Author timestamp of the branch tip; null if the branch has no commits |
| `HasUpstream` | `bool` | True when the branch has a resolved upstream. A URL-valued or missing `branch.<name>.remote` reports false. This field does not indicate whether the branch has unpushed commits. |

## BranchDivergenceCacheEntry object

An internal cache entry on `Repository.BranchDivergenceCache` that avoids recomputing per-branch history divergence and cheap merge detection when none of the three tip SHAs changed between refreshes. This field is a cache only: entries are keyed by `(BranchTipSha, ComparisonTipSha, BaseTipSha)`, pruned on every refresh to the repository's current local branches, and absent (`null`) for shallow repositories (`repository.Info.IsShallow`), because a shallow boundary can change the reachable commit graph without changing tip SHAs. Consumers should read `Branches`, `LocalOnlyBranchCount`, and `OldestLocalOnlyBranchDate` rather than this cache.

| Field | Type | Description |
|-------|------|-------------|
| `BranchTipSha` | `string` | Commit SHA of the local branch tip |
| `ComparisonTipSha` | `string` | Commit SHA of the comparison branch tip (`DefaultBranch` when resolved with a tip, else the base branch tip); null when neither exists |
| `BaseTipSha` | `string` | Commit SHA of the merge-detection base branch tip; null when no base branch has a tip |
| `Ahead` | `int` | Commits on `BranchTipSha` not reachable from `ComparisonTipSha` |
| `Behind` | `int` | Commits on `ComparisonTipSha` not reachable from `BranchTipSha` |
| `MergedBy` | `string` | Cheap merge tier (`ancestor` or `content`) against `BaseTipSha`, or null when unmerged |

## SubmoduleHealthInfo object

One unhealthy submodule in `Repository.SubmoduleHealth`, keyed by the submodule path. A healthy submodule has no entry.

| Field | Type | Description |
|-------|------|-------------|
| `Path` | `string` | Submodule path relative to the working directory |
| `Status` | `int` | The problem found, serialized as the enum's number (`Healthy` is 0 and never appears in an entry): `1` `Uninitialized` (declared and in the index but not checked out), `2` `WrongRef` (checked-out commit differs from the commit the index records), `3` `MissingFromIndex` (declared in `.gitmodules` but no gitlink in the index), `4` `MissingFromGitmodules` (gitlink in the index but not declared in `.gitmodules`), `5` `StaleUpstream` (checkout matches the gitlink, but the submodule remote's default branch has commits the gitlink does not), `6` `UpstreamUnknown` (checkout matches the gitlink, but staleness cannot be told: the submodule has no remote default branch to compare against, cannot be opened, does not have the recorded commit, or the comparison failed; also a submodule git-wizard refuses to open because its declared path leaves the repository or, on Windows, has a folder name ending in a period or a space; `Issues` says which). The remote default branch is the remote-tracking ref for the `HEAD` of `origin` (else of the first remote), then that remote's `main`, `master` or `develop`; local branches are not consulted and nothing is fetched by the comparison itself |
| `ExpectedCommitSha` | `string` | Commit the index records for the submodule; populated only for `WrongRef`, `StaleUpstream` and `UpstreamUnknown` (null for `Uninitialized`, `MissingFromIndex`, and `MissingFromGitmodules`) |
| `ActualCommitSha` | `string` | Commit checked out in the submodule; populated only for `WrongRef`, `StaleUpstream` and `UpstreamUnknown` (null for `Uninitialized`, `MissingFromIndex`, and `MissingFromGitmodules`) |
| `GitLinkSha` | `string` | Full SHA of the gitlink commit recorded in the index; null when `ExpectedCommitSha` is null |
| `BehindUpstreamCount` | `int` | Commits the gitlink commit is behind the tip of the submodule's remote default branch. Non-zero only for `StaleUpstream` |
| `Issues` | `string[]` | Human-readable descriptions of the problem |

## CommitInfo object

| Field | Type | Description |
|-------|------|-------------|
| `Hash` | `string` | 7-character short SHA |
| `Message` | `string` | First line of commit message |
| `Date` | `string` (ISO 8601) | Author date |
| `AuthorEmail` | `string` | Author email |

## Run metadata (`run` object)

`run` is an additive object on ordinary CLI report output and saved ordinary reports.
Its keys are lowercase: `created`, `refreshed`, `skipped` (integer callback counts),
and `warnings` (string array). All three counts are serialized even when zero.
Created counts accepted repository, initialized-submodule and worktree creation
callbacks; refreshed counts completion callbacks whose creation was observed first.
Skipped counts rejected ordering/invalid-path callbacks. An uninitialized submodule
does not increment created. Repeated accepted callbacks count separately.

Counts describe the full generation before display filtering. Cached reports retain
their generation metadata; older files can lack `run`. An ordinary CLI display of an
older cached file supplies zero counts and an empty warning array without rewriting
the file. Targeted merge preserves prior generation metadata. Automation inventory
schemas do not gain this field.

On exit 3, the ordinary report command emits no repository report and leaves published files untouched.
In text mode, informational output can precede the `Run:` counts line, followed by one line per warning.
With `--json`, stdout contains only an object with a `run` field; with `--silent`, there is no output.
The read-only inventory verbs (`--sweep`, `tags`, `branches`, `remotes`, `contains`, dry-run `prune`) and `--scan-only` do not refuse a
partial discovery: they scan the repositories that were discovered, mark the output as partial (see
[Partial discovery](#partial-discovery-of-the-inventory-verbs)) and exit 5. Machine-wide `prune --apply` still refuses
a partial or unusable discovery with exit 3, and the read-only inventory verbs exit 3 only when discovery is `Unusable`
(with diagnostics on stderr and empty stdout); `--scan-only` retains exit 1 on unusable discovery.

## Human report output

Flagged repositories also print `index-needs-refresh (DeadIndexLock)` or
`index-needs-refresh (StaleIndex)` beside their path. The desktop shows a warning
with an explanation and a **Refresh index** context action. The action refuses a
lock 10 minutes old or younger. An older lock is removed only when no `git`
process is running anywhere on the machine and an exclusive file-open probe
succeeds. Probe failures preserve the lock. A refusal retains the warning and
sets the row error to explain that a git process may be using the repository.
After safe cleanup, the action runs `git update-index --refresh` and refreshes
repository status. Exit code 1 with normal `needs update` output is accepted.
Stale-stat evidence identifies unchanged content needing a cache refresh, without
counting every stale entry or guaranteeing a speedup.

The default CLI report formats output as human-readable text rather than JSON:

```text
Repositories: 2; dirty=1 unpushed=1 stale=1 merged-branches=0 behind-remote=0
/repos/active: dirty, unpushed
/repos/old: stale
Run: created=2 refreshed=2 skipped=0
```

Use `git-wizard --json` for strict JSON report output. Ordinary report compact output is
`git-wizard --json --minified`. Bare `--minified` without `--json` exits 2 with a usage error.
Automation modes (`--sweep`, `tags`, `branches`, `remotes`, `contains`, `prune`) are always JSON and accept `--minified`.
Each option has one spelling: an unknown option such as `--summary`, `--print-minified`,
`--not` or a single-dash long option (`-paths`) exits 2 with a usage error.

## Exit codes

| Code | Meaning |
|------|---------|
| `0` | All repos clean, pushed, and not behind their remote, with no unhealthy submodule and nothing unknown |
| `1` | A complete report was produced and at least one repo has pending changes, unpushed commits, or is behind its remote (`BehindRemoteCount > 0`), has an unhealthy submodule (a `SubmoduleHealth` entry, on the repository, a nested submodule or a linked worktree), or has an unknown state: a `RefreshError`, or a submodule entry with status `UpstreamUnknown`. Also a `--paths` run in which an entry does not exist or is not a Git repository (unknown; with `--filter`, only matching entries count). Stale, merged-branch, detached-HEAD and not-publish-ready reasons are displayed but do not alter exit status. Also a run that failed before producing a report, for example when no configured search path is usable, and `--scan-only` when discovery is unusable |
| `2` | Command-line parsing or usage errors, including a `--paths` entry or `check` path refused on Windows because a folder name in it ends in a period or a space |
| `3` | A full-inventory report or `prune --apply` run's discovery cannot publish a full inventory (partial or unusable outcome); `--sweep`, `tags`, `branches`, `remotes`, `contains` and dry-run `prune` exit 3 only for an unusable outcome (nothing usable discovered). The previous `~/.GitWizard/report.json` and any requested `--save-path` file are left untouched, no full-report JSON document is emitted, and the prior `repositories.txt` is preserved per the list-reconciliation rules. Runs scoped by explicit `--paths` never produce this code |
| `4` | The report could not be saved. The command writes a diagnostic to stderr. See [Save failures](#save-failures) for what each command prints. |
| `5` | A machine-wide `--sweep`, `tags`, `branches`, `remotes`, `contains`, dry-run `prune` or `--scan-only` run completed over the repositories it discovered, but its discovery was partial. Inventory JSON carries a `Discovery` object; `--scan-only` prints paths on stdout and partial-discovery diagnostics on stderr. |

Exit 3 is distinct from exit 1 on purpose: a report-producing exit 1 means "a valid, complete report was
produced and repositories need attention", while exit 3 means "no trustworthy full inventory
exists for this run". A complete-empty discovery is a successful empty inventory, not exit 3:
it clears the repository list and publishes an empty report.

`git-wizard check <path>` produces no report and uses three of these codes: `0` ready, `1` not ready or unknown,
`2` usage error. See [CLI options](cli-options.md#ready-to-ship-check).

### Save failures

- An ordinary report saves `~/.GitWizard/report.json` first and then the requested
  `--save-path`, if supplied. If either save fails, no report is printed to stdout.
- `--merge` writes the merged report to its required `--save-path` and does not
  print a report to stdout.
- `--sweep`, `tags`, `branches`, `remotes`, `contains` and `prune` (dry run or `--apply`)
  print their JSON to stdout before attempting `--save-path`, unless `--silent`
  suppresses stdout. A save failure takes precedence over partial-discovery exit 5.
  For `prune --apply`, exit 4 does not undo repository changes already recorded in the report.

## Partial discovery of the inventory verbs

`--sweep`, `tags`, `branches`, `remotes`, `contains` and dry-run `prune` without `--paths` scan the repositories that discovery found even
when a configured search path does not exist or subtrees were access-denied (including readable siblings under a walked
root whose other subtrees were access-denied). Such a run exits `5` and its JSON gains a top-level `Discovery` object,
omitted from a complete run. `--scan-only` prints the discovered paths and exits `5` the same way (`1` when discovery
is unusable). Machine-wide `prune --apply` still refuses a partial discovery with exit `3` before mutating any
repository; explicit `--paths` runs are unaffected. Stderr names each missing search path and each incompletely
searched root.

| Field | Type | Description |
|-------|------|-------------|
| `Discovery.Complete` | `bool` | Always `false` when the object is present |
| `Discovery.MissingSearchPaths` | `string[]` | Configured search paths that do not exist or could not be expanded; nothing under them was searched |
| `Discovery.FailedRoots` | `object[]` | Roots searched incompletely |
| `Root` | `string` | The drive or search root |
| `Error` | `string` | The failure message |
| `AccessDeniedSubtreeCount` | `int` | Subtrees under the root that were access-denied; the index sources report this count only, so the folder names are unavailable. Zero for other failures |

Repositories under a root that failed as a whole (for example an index that could not be read), or inside an
access-denied subtree, are absent from the output; the marker is how a script learns of it. Dry-run `prune` reads each
discovered repository's own branches, stashes and worktree list, never the discovery inventory, so a partial discovery
only narrows which repositories it lists.

## Repository sweep output (`--sweep`)

The automation-focused sweep is a separate contract from the cached report above. Its schema version starts at `1.0`, and its arrays, `DetachedHeadCommitCount` and `StashCount` are always serialized even when empty or zero.

```json
{
  "SchemaVersion": "1.0",
  "Repositories": [
    {
      "Path": "/work/example",
      "DirtyTrackedFiles": ["README.md"],
      "UnpushedBranches": [
        { "Name": "feature/local", "CommitCount": 2 }
      ],
      "DetachedHeadCommitCount": 0,
      "StashCount": 1
    }
  ]
}
```

| Field | Type | Description |
|-------|------|-------------|
| `SchemaVersion` | `string` | Sweep contract version, currently `"1.0"` |
| `Repositories` | `RepositorySweepItem[]` | Path-sorted repository results |
| `Path` | `string` | Repository path supplied by explicit paths or fresh discovery |
| `DirtyTrackedFiles` | `string[]` | Path-sorted staged or unstaged tracked changes; untracked files are excluded. Always empty for a bare repository, which has no working tree |
| `UnpushedBranches` | `UnpushedBranchInfo[]` | Local branches reaching commits absent from every local remote-tracking ref |
| `Name` | `string` | Local branch name |
| `CommitCount` | `int` | Commits reachable from this branch and no remote-tracking ref |
| `DetachedHeadCommitCount` | `int` | Commits reachable from a detached HEAD and no remote-tracking ref, including any that a local branch also reaches. 0 when HEAD is on a branch |
| `StashCount` | `int` | Entries under `refs/stash` |
| `Error` | `string` | Optional repository-local scan error; other repositories are still reported |

Without `--paths`, the sweep inspects every discovered repository and, recursively, its linked worktrees and initialized submodule checkouts, each as its own `Repositories` entry; they can be outside the search paths. A linked worktree shares branches and stashes with its main repository, so both entries list them. Under a drive root search path, discovery finds no `.git` files, so a linked worktree there is listed only when its main repository is also discovered; one whose main repository is outside the search paths is not reported. A worktree or submodule checkout that cannot be opened and was not itself discovered has no entry. With `--paths`, only the supplied paths are inspected.

`--sweep` does not contact remotes. Run an explicitly approved fetch first when the audit requires current server state. A completed sweep exits `0` even when it finds work; findings are data. Parser or process failures retain the CLI's non-zero error behavior.

## Tag inventory output (`tags`)

`git-wizard tags` inspects every clone (including submodule checkouts and linked worktrees) for tags matching a pattern, and queries remotes via `git ls-remote --tags` to verify whether the tag still exists upstream.

```json
{
  "SchemaVersion": "1.0",
  "MatchPattern": "archive/*",
  "Repositories": [
    {
      "Path": "/work/repo-a",
      "Tags": [
        {
          "Name": "archive/2026-01",
          "CommitSha": "d670460b4b4aece5915caf5c68d12f560a9fe3e4",
          "ExistsOnRemote": true,
          "Remotes": ["origin"]
        }
      ]
    }
  ]
}
```

| Field | Type | Description |
|-------|------|-------------|
| `SchemaVersion` | `string` | Contract version, currently `"1.0"` |
| `MatchPattern` | `string` | Glob pattern matched against tag names (e.g. `archive/*`, default `*`) |
| `Repositories` | `RepositoryTagItem[]` | Repositories holding at least one matching tag |
| `Path` | `string` | Absolute path to repository |
| `Tags` | `TagInfo[]` | Matching tags in this repository |
| `Name` | `string` | Tag name |
| `CommitSha` | `string` | Target commit SHA |
| `ExistsOnRemote` | `bool` | `true` when at least one successfully queried remote holds this tag. When `Error` is absent, `false` confirms absence only at configured, nonempty fetch URLs. Push-only remotes are not queried. When `Error` is set, `false` means no confirmed hit rather than proof of absence |
| `Remotes` | `string[]` | Successfully queried remote names that still hold this tag |
| `Error` | `string` | Optional sanitized error if the repository could not be inspected or a remote tag lookup failed (records the first failure; omitted when null) |

## Remote inventory output (`remotes`)

`git-wizard remotes` scans repositories, linked worktrees, initialized submodule checkouts and module directories without fetching. `--match` is a case-insensitive glob by default; `--regex` selects an unanchored, case-insensitive .NET regular expression. Fetch and push URLs are matched after credential removal, and only matching remotes are listed. Tracked changes set `Dirty`; untracked files and submodule changes do not. Module directories have no `Dirty` value.

```json
{
  "SchemaVersion": "1.0",
  "MatchPattern": "*/old-namespace/*",
  "MatchKind": "glob",
  "Repositories": [
    {
      "Path": "/work/repo-a",
      "Kind": "repository",
      "Remotes": [
        { "Name": "origin", "Url": "https://forge.example/old-namespace/repo.git" }
      ],
      "CurrentBranch": "main",
      "Dirty": false
    }
  ]
}
```

| Field | Type | Description |
| --- | --- | --- |
| `SchemaVersion` | `string` | Contract version, currently `"1.0"` |
| `MatchPattern` | `string` | Pattern used to match fetch and push URLs |
| `MatchKind` | `string` | `glob` or `regex` |
| `Repositories` | `RepositoryRemoteItem[]` | Path-sorted repositories with at least one matching remote, or an unreadable repository |
| `Path` | `string` | Path to the checkout or module directory |
| `Kind` | `string` | `repository`, `worktree`, `submodule` or `module-directory` |
| `Remotes` | `RemoteInventoryInfo[]` | Matching remotes with `Name`, credential-stripped `Url` and optional `PushUrl` |
| `CurrentBranch` | `string` | Current local branch; null for detached HEAD |
| `Dirty` | `bool` | Whether tracked files differ; omitted for bare repositories and module directories |
| `Error` | `string` | Optional repository-local inspection or status error |

## Commit containment output (`contains`)

`git-wizard contains <REVISION>...` resolves each argument independently in each object store. Full-length object ids use in-process object-database presence checks whenever LibGit2Sharp can open the repository; no branch walk or git process occurs for an absent object on that path. Orphan module directories whose missing working copy prevents that open use `git cat-file -t` for presence and type before any branch walk. Short ids and refs are resolved per repository. Results include objects found and any inspection errors. Commits then use `git for-each-ref --contains` over local heads only. Linked worktrees share one result and appear in `SharedBy`. Borrowed alternate objects count as present. The command does not query remotes; finding no matches is a successful result on complete discovery.

```json
{
  "SchemaVersion": "1.0",
  "Requested": ["main"],
  "Results": [
    {
      "Argument": "main",
      "Repositories": [
        {
          "Path": "/work/repo-a",
          "SharedBy": ["/work/repo-a-linked"],
          "Sha": "d670460b4b4aece5915caf5c68d12f560a9fe3e4",
          "Branches": ["main"],
          "BranchWalk": "complete"
        }
      ]
    }
  ]
}
```

| Field | Type | Description |
| --- | --- | --- |
| `SchemaVersion` | `string` | Contract version, currently `"1.0"` |
| `Requested` | `string[]` | Arguments in command-line order |
| `Results` | `ContainsResult[]` | One result per argument |
| `Argument` | `string` | The original revision argument for this result |
| `Repositories` | `ContainsRepositoryItem[]` | Object stores holding the resolved object or reporting an inspection error; empty when neither was found |
| `Path` | `string` | Path used to represent the object store |
| `SharedBy` | `string[]` | Other worktree paths sharing this object store |
| `Sha` | `string` | Resolved full object id, empty if an error prevented resolution |
| `Branches` | `string[]` | Local branches reaching a commit; empty for other object types or tag-only commits |
| `BranchWalk` | `string` | `complete`, `timeout` or `failed`; a failed walk never means absent |
| `Error` | `string` | Optional inspection or branch-walk error |

## Prune output (`prune`)

`git-wizard prune` uses the same base-branch resolution and merge tiers as `branches`. It is a dry run unless `--apply` is passed. `--branches` / `--stashes` limit it to one kind; neither means both. With `--apply` it deletes merged branches and drops merged stashes. Linked worktrees are handled once with their main checkout. A branch that a stopped rebase (including the refs `--update-refs` will move) or a running bisect will return to counts as checked out.

```json
{
  "SchemaVersion": "1.1",
  "Applied": false,
  "Candidates": [
    {
      "Repository": "/work/repo-a",
      "Kind": "branch",
      "Name": "feature/landed",
      "Sha": "4b825dc642cb6eb9a060e54bf8d69288fbee4904",
      "MergedBy": "squash",
      "Action": "would-delete"
    }
  ],
  "Errors": []
}
```

| Field | Type | Description |
|-------|------|-------------|
| `SchemaVersion` | `string` | Contract version, currently `"1.1"` |
| `Applied` | `bool` | True when `--apply` was passed |
| `Candidates` | `PruneCandidate[]` | Branch and stash results |
| `Repository` | `string` | Path of the repository holding the candidate |
| `Kind` | `string` | `branch` or `stash` |
| `Name` | `string` | Branch name, or `stash@{n}` |
| `Sha` | `string` | Inspected branch tip or stash commit SHA, empty when unavailable |
| `MergedBy` | `string` | Tier from the branch inventory; null when unmerged |
| `Action` | `string` | `would-delete`, `deleted` or `skipped` |
| `SkipReason` | `string` | `not-merged`, `base-branch`, `checked-out`, `checked-out-in-worktree`, `worktree-list-failed` (git could not list worktrees, or a worktree's rebase or bisect state could not be read; no branch in the repository is deleted), `symbolic-ref`, `delete-failed`, `not-confirmed` (library callers that restrict a run to confirmed SHAs, such as the UI's Clean button; the CLI never emits it), `stash-mismatch` (`git stash drop` removed another entry or did not name the dropped SHA; what it removed was stored back, or a repository error says where it is), `stash-missing` (the stash left the list before its drop), `stash-drops-stopped` (the repository has an unreadable stash, or a stash could not be archived, listed or restored), or `unreadable` (this stash commit or its index or recorded untracked parent commit is missing from the object database) |
| `Message` | `string` | Stash message (stashes only) |
| `Errors` | `object[]` | Repositories that could not be inspected, and repositories with an unreadable stash or where a stash could not be archived, listed or stored back (`Repository`, `Error`; a failed restore names the archive ref that keeps the stash) |

Immediately before deleting a branch, `prune --apply` re-reads the main checkout's `HEAD` and `git worktree list --porcelain` and skips the branch (`checked-out`) if any checkout or worktree now has it checked out, then deletes with `git update-ref --no-deref -d refs/heads/<name> <sha>` (matching the inspected tip SHA without dereferencing symbolic refs) followed by best-effort cleanup of `branch.<name>.*` config. Symbolic refs under `refs/heads/*` are skipped during inventory (`symbolic-ref`). Each branch deletion prints a restore command (`git -C '<repo>' branch '<name>' <sha>`) to stderr.

### Stash archive refs

git addresses a stash only by its position in the `refs/stash` reflog, so a `git stash push` between inspection and `git stash drop stash@{n}` would make the drop remove a different stash. git has no drop that targets a commit: `git stash drop` and `git reflog delete` address an entry by position or by date, and two stashes pushed in the same second share a date. `prune --apply` therefore never trusts a position:

1. Before any drop in a repository it creates `refs/git-wizard/stash-archive/<sha>` for every stash entry with `git update-ref <ref> <sha> ""` (create-only). An existing archive ref for the same commit, left by an earlier run, counts as archived. Every stash commit listed at that point is then reachable whatever happens to the reflog.
2. It drops merged stashes highest index first. Immediately before each drop it re-reads `git stash list`, archives any new entry, and drops the candidate's current position. It then parses the SHA in git's `Dropped stash@{n} (<sha>)` line; output with no SHA is a mismatch, never success.
3. On a mismatch it first creates the archive ref for the SHA git reported dropping, which may be a stash pushed after the re-read. It then stores back, with `git stash store -m '<original message>' <sha>`, that entry and every entry that was listed before the drop and is gone now, checks each is listed again, and reports the candidate `stash-mismatch`. If a restore fails it reports a repository error naming the archive ref and drops no further stash in that repository. Output that names no SHA while every stash listed before the drop is still listed is also a repository error: the drop may have removed a stash pushed after the re-read, which `git fsck --unreachable --no-reflogs` lists until `git gc` prunes it.
4. At the end of the run, the archive ref of each confirmed, dropped stash moves to `refs/git-wizard/stash-dropped/<sha>`. Every other archive ref stays, including refs for stashes that are still listed, because a concurrent prune of the same repository may depend on them. The run prints a restore hint for each archive ref whose stash is not listed (dry runs print these hints too).
5. The next `--apply` run that considers stashes deletes every `refs/git-wizard/stash-dropped/*` ref before it drops anything. Until then the dropped stash survives `git gc`; this is the undo window.

Crash protection covers the stashes listed at the re-read before each drop: each has an archive ref before git rewrites the reflog. A stash pushed between that re-read and the drop is protected only once git's output names it and step 3 archives it. If the process dies in that gap, or git's output names no SHA, the stash survives only as an unreachable commit: `git fsck --unreachable --no-reflogs` lists it until `git gc` prunes it (by default, unreachable objects younger than two weeks are kept).

Each confirmed drop prints `Dropped stash@{n} (<sha>); restore with: git -C '<repo>' stash store -m '<message>' <sha> (refs/git-wizard/stash-dropped/<sha> keeps it until the next prune --apply)` to stderr. Each archive ref left behind prints `Stash <sha> is not in the stash list; refs/git-wizard/stash-archive/<sha> keeps it. Restore with: git -C '<repo>' stash store -m '<message>' <sha> && git -C '<repo>' update-ref -d refs/git-wizard/stash-archive/<sha>`. To list every archived or recently dropped stash by hand, run `git for-each-ref refs/git-wizard/`. Delete an archive ref with `git update-ref -d <ref>` once its stash is restored or no longer wanted.

## Branch inventory output (`branches`)

The inventory commands (`--sweep`, `tags`, `branches`, `remotes`, `contains`, `prune`) omit members whose value is null, so `BaseBranch`, `MergedBy`, `UpstreamBranch` and `Error` are absent rather than null when unset.

`git-wizard branches` inspects every clone for local branches and stashes, comparing against the specified base branch (`--not-merged <base>`) or each repository's default branch. The default prefers `refs/remotes/origin/HEAD`, then `origin/main`, `origin/master`, `origin/develop`, then local main/master/develop, then the checked-out branch, so a stale local `main` is not the comparison point; the local counterpart of a remote base is omitted unless it has unpushed commits (`UniqueCommitCount > 0`). It calculates upstream tracking divergence and a `UniqueCommitCount` that proves zero data loss before branch deletion. `--local-only` keeps branches with `UniqueCommitCount > 0` and `MergedBy` null, and only unmerged stashes. Schema 1.1 added `MergedBy` and `Stashes`.

Upstream tracking is resolved only when the branch's configured remote exactly
matches a configured remote name. URL-valued remotes, missing remote names, and
the local-upstream value `.` are reported as untracked rather than failing the
repository inventory. In those cases `HasUpstream` is false, `UpstreamBranch` is
null, and both upstream divergence counts are zero. Base-branch divergence and
`UniqueCommitCount` are still calculated normally. When a configured remote's
tracking branch reference is absent locally, upstream divergence counts are zero.

```json
{
  "SchemaVersion": "1.1",
  "BaseBranch": "main",
  "Repositories": [
    {
      "Path": "/work/repo-a",
      "DefaultBranch": "main",
      "Branches": [
        {
          "Name": "feature/unpushed",
          "IsMerged": false,
          "AheadOfBase": 2,
          "BehindBase": 0,
          "HasUpstream": false,
          "AheadOfUpstream": 0,
          "BehindUpstream": 0,
          "UniqueCommitCount": 2,
          "LastCommitDate": "2026-08-24T00:00:00+00:00"
        }
      ],
      "Stashes": [
        {
          "Index": 0,
          "Message": "On main: wip",
          "Sha": "4b825dc642cb6eb9a060e54bf8d69288fbee4904",
          "IsMerged": false
        }
      ]
    }
  ]
}
```

| Field | Type | Description |
|-------|------|-------------|
| `SchemaVersion` | `string` | Contract version, currently `"1.1"` |
| `BaseBranch` | `string` | Base branch specified on CLI (absent if using default branch per repository) |
| `Repositories` | `RepositoryBranchItem[]` | Repositories holding local branches |
| `Path` | `string` | Absolute path to repository |
| `DefaultBranch` | `string` | The repository's default branch name |
| `Branches` | `BranchInventoryInfo[]` | Local branches in this repository |
| `Name` | `string` | Local branch name |
| `IsMerged` | `bool` | Whether `MergedBy` is set |
| `MergedBy` | `string` | First tier proving the branch is in the base: `ancestor` (`AheadOfBase == 0`), `patch-id` (every commit has a patch-equivalent on the base: rebase merge), `squash` (the branch's combined diff matches one base commit: squash merge), `content` (exact entries or the regular-file text check below); null when no tier proves a match. The squash tier writes an unreferenced synthetic commit that `git gc` removes. |
| `AheadOfBase` | `int` | Commits on this branch not reachable from the base branch |
| `BehindBase` | `int` | Commits in the base branch not reachable from this branch |
| `HasUpstream` | `bool` | Whether this branch tracks an upstream remote branch |
| `UpstreamBranch` | `string` | Name of upstream tracking branch |
| `AheadOfUpstream` | `int` | Commits ahead of upstream branch |
| `BehindUpstream` | `int` | Commits behind upstream branch |
| `UniqueCommitCount` | `int` | Count of commits reachable only from this branch and not on base branch or any remote branch. When 0, the branch is safe to delete with zero data loss. |
| `LastCommitDate` | `string` (ISO 8601) | Timestamp of the branch tip commit |
| `Stashes` | `StashInventoryInfo[]` | Stashes, newest first (`Index`, `Message`, `Sha`, `IsMerged`, `MergedBy`, `IsUnreadable`); `IsUnreadable` is true when the stash commit or its index or recorded untracked parent commit is missing from the object database (when the stash commit itself is missing, `Sha` identifies the missing commit from the reference and `Message` is empty unless the reflog entry at that index matches the SHA; an unreadable stash is never merged); `MergedBy` is `content` when every path the stash changes (working tree, differing staged versions and untracked files) is identical on the base |
| `Error` | `string` | Optional repository error if repository could not be inspected |

The branch `content` tier accepts exact entries regardless of mode. For different
entries, every zero-context hunk from the merge base to the branch must also
appear from the merge base to the target, at the same old-side range and with the
same lines. This in-process comparison requires regular files with matching modes
and declines binary comparisons, patches containing U+FFFD, and histories with a
merge commit on the branch after the selected merge base. It checks whether the
target already has the branch's changes for pruning, not whether Git would merge
cleanly or produce the same tree. Merge attributes and drivers are not consulted.

# Directory-root index integration

Every configured search root opens its own `FileIndex` using `FileIndexOptions.Root`.
Retained repositories outside the configured roots add exact-root views. A retained
repository inside a configured search root is covered by that view. Prepared discovery
owners are reused by root identity; watch arming requires the exact requested root set.

`ProducerSelection.Automatic` lets MFTLib select MFT or a directory walk. Discovery opens roots
cache-only and then rescans a root that has no usable block; that rescan keeps the MFT
producer, so declined or unavailable elevation fails the root and the discovery is unusable,
with no walk. One discovery pass, or one watch start from its rescans through arming,
launches the broker at most once, so one decline or timeout does not prompt again for the
other roots, and each root reports the first attempt's cause. A later user action may prompt
once: a prepared session with a root whose MFT was unavailable for declined or missing
elevation is disposed and reopened, not reused. Other eligibility reasons, such as a
non-NTFS volume, can select a walk. A failure during an MFT scan remains a failure.
`--no-mft` selects uncached `WalkOnly` opens and is the way to walk without elevation.
`RootStatus.Producer` and `MftUnavailable` describe what happened.

All names are stored. MFT blocks describe whole-volume metadata; queries on a directory
view are implicitly limited by MFTLib. GitWizard queries `.git` and `HEAD`, applies
candidate admission and validates repository structure. The application cache tag is
`GWMI` version 3. MFTLib validates scan shape independently, including `IncludeFreed`.

Directory walks prune `.git` contents and apply the configured ignored, hidden and
temporary-directory policy. The same options-configuration dependency reaches session,
default discovery, walk and watch opens. Tests apply `SyntheticVolumeFacts.Apply`
to the actual options and supply owned roots. Auxiliary clone roots have a dependency
provider so inventory tests can supply owned clone directories.

MFTLib owns alias resolution. GitWizard reads opened indexes' root paths and projects
configured admission policy into those coordinates. It does not resolve junctions,
symbolic links, mounted folders or substituted drives independently. Root keys remain
the caller's keys even when result paths use the resolved spelling. Status lookup uses
the configured key, but a successful root observation names the resolved root, so a
partial reconciliation prunes a stale resolved path that the root rescanned. A failed
observation keeps the configured root, and saved entries under it are retained.

On Windows, discovery names folders ending in a period as skipped and omits their
subtrees. It also skips repositories whose own folder name ends in a space; other
trailing-space folders can still contain discoverable repositories. Git can open a
different folder at those skipped paths. To scan descendants of a search root
ending in a space, specify its extended path (`\\?\` for a drive path or `\\?\UNC\`
for a share). An ordinary configured spelling with a dotted component or a
space-suffixed leaf can still use normal Windows root validation if the literal
directory is conclusively absent. CLI Live likewise treats a retained path's
trailing space as saved-list padding only when the literal directory is absent.
Ordinary desktop Refresh also preserves existing literal space-suffixed entries
in the saved list (kept in the file, not displayed or written to the cached
report) rather than trimming or dropping them when checking or cleaning other
entries, and treats a trailing space as saved-list padding only when the
literal directory is absent. CLI ordinary cached-list reuse resolves saved lines
with the same trailing-space rule (skipping existing literal space-suffixed
entries with a warning rather than trimming them onto a sibling, treating
trailing spaces as padding only when the literal directory is absent). On
Windows it also skips any resolved saved path with a folder component ending in
a period and warns using the original saved path. Cached-list reuse leaves
`repositories.txt` untouched even if every saved path is skipped.
Complete-inventory reconciliation
(including desktop Live start after Refresh) preserves saved literal
space-suffixed entries outside completely observed search roots when the literal
directory exists on disk.
Desktop Rebuild carries those reconciled rows through the final saved-list write.
Full-inventory `prune`, `remotes`, `contains`, `branches` and `tags` name skipped saved
literal space-suffixed paths and the reason on stderr without changing stdout or scan coverage.
An existing scan diagnostic also covers the equivalent extended drive or UNC spelling in
the saved list.
Discovery reports incomplete coverage for the omitted paths and preserves saved
entries there. If naming exclusions are the only gaps and a root was observed
completely, discovery can save a first repository list while reporting a partial
scan. If every root is skipped, discovery is unusable and leaves the list untouched.
Windows Live uses the same naming rules for additions during and after startup.

Directory-root volume identity comes from watch notifications and checkpoint-loss
observations. A configured path's letter is not a volume resolver. Each supported view
is armed; sibling views on one volume must all catch up before that volume reports ready.
Per-root event versions are checked before projecting a volume-level readiness version.
Overlapping views route a change through one outermost participating root, considering
both paths of a rename. Routing uses the resolved path recorded when the watch
started, so an old-path deletion is still delivered while a view is absent, without
interrupting sibling views. A directory view remains bound to its configured
location and can resolve again when that path returns. If a directory view goes
offline during startup catch-up, it is treated as unobserved partial scope so
previously cached entries under it remain until the next complete refresh. Moving
or deleting a strict ancestor above a configured Windows directory root without an
outer view is outside MFTLib's directory-view routing and does not deliver child
deletions. Startup scope projection skips unavailable resolved paths. Event
subscriptions detach before stop/disposal.

Active-session serials come from `RootStatus.VolumeSerial`. A null serial prints
`unavailable` and cannot match a dismissed journal warning. Cached-file inventory keeps
the serial recorded in the cached file. Indexes are disposed before their broker session.

At the pinned dependency revision, eligible views with one source instance, volume,
serial, normalized cache directory and cache tag share one volume scan. GitWizard opens
all roots in a session with one source instance. A view with a different share key or
contested canonical ownership can still use private fallback.

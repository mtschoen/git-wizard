# CLI options

Run `git-wizard --help` or `git-wizard <subcommand> --help` for command-specific usage. This is the canonical
flag list. `AgentInstructionsTests` checks it against parser source and help.

## Root command

| Flag | Meaning |
| --- | --- |
| `--help` | Print usage (`-h`, `-?`). |
| `--version` | Print the version inherited from `Directory.Build.props`. |
| `--verbose` | Enable verbose logging (`-v`). Commands that discover repositories also write discovery progress to stderr; while a discovery walks directories, that is at most one line of running totals per second. |
| `--silent` | Suppress console logging (`-s`). |
| `--rebuild-report` | Build the report instead of loading the cached report. |
| `--no-refresh` | Use the cached report when available for an ordinary run without `--paths`. On a cache miss, refresh repositories from the cached list or discovery. Explicit `--paths` runs refresh the supplied repositories. |
| `--rebuild-repo-list` | Discover current membership instead of reading the cached list. |
| `--rebuild-all` | Rebuild both list and report. |
| `--setup-defender` | Configure Windows process-name exclusions, with UAC; refuses with exit 1 without elevating when Windows Defender is not the active antivirus (such as on managed machines). |
| `--scan-only` | Print discovered paths and exit; implies membership rebuild. |
| `--no-mft` | Select uncached WalkOnly indexes, without MFT scanning, elevation or NTFS journal watch. |
| `--fetch` | Before reporting, run `git fetch --all` in every surveyed repository, its linked worktrees and initialized submodules, recursively. Git's terminal prompt and Git Credential Manager dialogs are off (`GIT_TERMINAL_PROMPT=0`, `GCM_INTERACTIVE=never`) and OpenSSH gets `-o BatchMode=yes`; configured askpass programs (`GIT_ASKPASS`, `core.askPass`, `SSH_ASKPASS`) and stored credentials still apply, and a `GIT_SSH` or non-OpenSSH client is run as configured. The fetch does not prune; a second question per remote (`git remote prune --dry-run`) finds tracked branches deleted there, and those refs no longer count as pushed. A failed fetch is recorded as that entry's `RefreshError` (`Fetch failed: ...`). Applies to the ordinary report and `--merge`; with `--no-refresh` or another mode it exits 2. |
| `--no-local-commit-count` | Skip the single walk that counts local commits absent from every remote-tracking branch. |
| `--no-worktrees` | Do not enumerate or refresh linked worktrees of the refreshed repositories or their submodules, so their entries carry no `Worktrees` map. A linked worktree named in `--paths` or found by discovery still gets its own entry. Applies to the ordinary report and `--merge`; `--no-refresh` cache hits and other root modes ignore it. Worktree entries already stored in the cached report or the `--merge` target are kept ([details](report-schema.md#linked-worktrees)). |
| `--json` | Print the ordinary report as strict JSON. |
| `--sweep` | Print automation JSON for tracked dirty files, unique branch commits and stashes. |
| `--merge` | Merge explicit paths into the report at the required save path. |
| `--clear-cache` | Delete cached list/report, preserving config and index blocks. |
| `--clear-index-cache` | Clear unlocked supported index blocks and exit; preserve lock files. |
| `--index-cache-status` | Inspect cache policy and exit; cannot combine with deletion flags. |
| `--delete-all-local-files` | Refuse if the index subtree exists; otherwise delete local files. |
| `--minified` | Compact JSON output; ordinary reports require `--json`. |
| `--db-size` | Print local-files directory size and exit. |
| `--all-branches` | Include clean/merged/no-work branches. |
| `--watch` | Stream repository changes and readiness; verbose adds timestamps and drive/startup detail. |
| `--filter` | Case-insensitive path substring (`-f <PATTERN>`). |
| `--paths` | Explicit repositories: newline-separated file or comma-separated list (`-p <PATHS>`). On Windows an entry with a folder name ending in a period or a space exits 2, so leave no space before a comma. |
| `--save-path` | Save JSON by atomically moving a temporary file from the destination directory to the supplied path. An ordinary `--no-refresh` cache hit only displays the cached report. |
| `--config-path` | Read the supplied configuration file. |

## Inventory subcommands

`tags`, `branches`, `prune`, `remotes` and `contains` share paths, filter, save-path, config-path, minified,
no-mft, verbose, silent and help from the table above. Those root options mean the same before or after the subcommand: `git-wizard --no-mft tags` equals `git-wizard tags --no-mft`. A value given in both places resolves to the one after the subcommand. Any other root option before a subcommand, such as `git-wizard --watch tags`, exits 2 naming the option and the subcommand.

| Flag | Command | Meaning |
| --- | --- | --- |
| `--match` | tags | Tag glob (`-m`), default `*`. |
| `--match` | remotes | Remote URL glob (`-m`), default `*`; matches credential-stripped fetch and push URLs case-insensitively. |
| `--regex` | remotes | Treat the match pattern as an unanchored .NET regular expression instead of a glob. |
| `REVISION...` | contains | One or more required positional object ids, short ids or refs. With no revisions, `contains` prints usage and exits 2. |
| `--not-merged` | branches | Keep only branches not merged into the supplied branch (a value is required). Without the flag no merged filter is applied and each repository's default branch is the divergence base. |
| `--local-only` | branches | Keep unmerged branches with commits on no remote-tracking ref, and unmerged stashes. |
| `--branches` | prune | Consider local branches (neither flag means branches and stashes). |
| `--stashes` | prune | Consider stashes (neither flag means branches and stashes). |
| `--apply` | prune | Delete eligible branches and drop eligible stashes; without it prune is a dry run. Every listed stash is first archived under `refs/git-wizard/stash-archive/<sha>`, and each dropped stash stays reachable from `refs/git-wizard/stash-dropped/<sha>` until the next `--apply` run that considers stashes ([details](report-schema.md#prune-output-prune)). |
| `--base` | prune | Base branch to compare against (default: origin's default branch, then local main/master/develop). |

## Ready-to-ship check

`git-wizard check <PATH>` judges one checkout. It takes `--verbose`, `--silent` and `--help`; any other root option
exits 2, as does a missing or second path. It always fetches the checkout and every initialized submodule, as
`--fetch` does, and neither reads nor writes the cached report.

The first output line is `<path>: ready`, `<path>: not ready` or `<path>: unknown`, followed by one
`<path>: <reason>` line per finding. Ready means the report's publish-ready rule: no pending changes; `HEAD`
contains the tip of the remote default branch and is on a remote-tracking ref; `HEAD` is detached or on the branch
named like the remote default; not behind its upstream; and every submodule healthy and pushed, recursively.
`unknown` means nothing is known to be wrong but a check could not be made: a fetch or refresh failed, a default
branch cannot be resolved, or the path is not a repository. Other linked worktrees of the repository do not affect
the answer. Exit 0 is ready; exit 1 is not ready or unknown.

Implementation: `git-wizard/CliParser.cs`, `CliParser.Subcommands.cs` and
`RunConfiguration.cs`. Elevated child dispatch is internal and is not a user option.
On Linux the sudo-elevated `--watch` child returns new data-folder entries to the invoking user (`SUDO_UID`) just after creation.
A hard kill between creation and repair can still leave a root-owned entry until the next elevated start.

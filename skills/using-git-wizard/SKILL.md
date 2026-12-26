---
name: using-git-wizard
description: Use when a question spans many git repositories or worktrees on a machine - stale worktree or branch cleanup, which branches are merged or squash-merged, unpushed or local-only commits, dirty checkouts, stashes, tag inventory, or a pre-travel, migration or maintenance sweep - and before writing a loop of git status, rev-list, merge-base or merge-tree across repos.
---

# Using git-wizard

## Overview

git-wizard already answers fleet-wide git questions as JSON: what is dirty, what is unpushed, which branches have landed and which exist nowhere else. Ask it before hand-rolling per-repo git loops. Dry runs do not delete branches or drop stashes, but complete discovery can replace `repositories.txt` and dry-run merge detection can write a dangling Git object. Switching checkouts, removing worktrees and `prune --apply` are explicit mutations, not audit operations.

Resolve the CLI with `command -v git-wizard`. If it is absent, report the host and stop; do not download a release. From a built checkout, `dotnet /path/to/git-wizard.dll` stands in for `git-wizard`.

## Quick reference

| Question | Command |
| --- | --- |
| What work is not safely remote-backed? | `git-wizard --sweep --minified` |
| Which branches and stashes exist only on this machine? | `git-wizard branches --local-only --minified` |
| Which local branches and stashes have already landed? | `git-wizard prune --minified --no-mft` (dry run; about a minute is normal) |
| Delete everything eligible in the approved scope | `git-wizard prune --apply` plus the dry run's scope/base/kind options (needs explicit owner approval) |
| Do these tags exist on the remotes? | `git-wizard tags --match '<glob>'` |
| Which repositories does discovery see? | `git-wizard --scan-only` |

`--help` on the root command and on each subcommand lists every flag. Schemas are in `docs/report-schema.md`.

## Scope the run first

A run across all configured search roots takes minutes and can fail outright. When the question names repositories, pass them with `--paths <file-or-comma-list>`, written as ordinary paths (single backslashes on Windows; write a path file with a quoted heredoc so the shell leaves them alone). `--filter <substring>` narrows what is reported, not what is discovered: a `--filter` run without `--paths` still scans all configured search roots.

For branch and prune commands, list main checkouts only: branches held by linked worktrees appear under the main checkout. A sweep without `--paths` follows each discovered repository to its linked worktrees and submodule checkouts. For a `--paths` sweep, explicitly include every linked worktree and relevant submodule checkout; passing only the main checkout does not audit their dirty files. Submodules, including each worktree's copy, are reported as repositories of their own, with their own candidates. Group results by `Repository` and say whether the answer includes them. A `<name>-worktrees` folder whose `<name>` is not a directory belongs to a submodule: `git -C <worktree> rev-parse --git-common-dir` prints a path through `<parent>/.git/modules/...`; pass that parent for branch and prune commands. Pointing at a repository with submodules audits them too. `--filter <PATTERN>` is include-only. Dropping rows from a report changes what the owner sees, not where the command acts.

In a shell where nobody can answer an elevation prompt, pass `--no-mft`.

## Reading a run

- Capture stdout only; diagnostics go to stderr. Over SSH: `ssh -- "$host" 'git-wizard --sweep --minified' > "$host-sweep.json"`.
- Check the exit code before the JSON. `0` means a complete report and says nothing about findings: a sweep that lists unpushed branches still exits `0`. `5` means partial discovery: read-only inventory commands (`--sweep`, `tags`, `branches`, dry-run `prune`) include a top-level `Discovery` summary (`MissingSearchPaths`, `FailedRoots`) in JSON, while `--scan-only` prints a plain path list. In both cases stderr names what could not be searched. `3` means inventory found nothing usable, or an ordinary report or `prune --apply` refused an incomplete discovery. `--scan-only` exits `1` when discovery is unusable; the ordinary report (no subcommand, no `--sweep`) exits `1` when a repository needs attention, has an unhealthy submodule, or could not be read.
- Each command has its own shape. Sweep and branches have `Repositories`; prune has `Candidates`, `Errors` and `Applied`.
- stderr can run to hundreds of kilobytes of stack traces. `grep 'Discovery error'` finds the lines that matter.
- Validate before summarizing: `jq -e '.SchemaVersion and (.Repositories | type == "array")'` for sweep and branches, `.Candidates` for prune.
- A per-repository `Error` means that repository was not audited. Report it as incomplete, not clean.
- A `--paths` entry that does not exist or is not a repository makes the ordinary report exit `1` and print it as `unknown`. Sweep, branches and prune do not fail for it: compare the repositories in the output with the list you passed.
- The ordinary report fetches only with `--fetch` (submodules included); a `Fetch failed:` `RefreshError` means that entry's remote comparison is unknown, not clean.
- Sweep, branches and prune do not fetch: their comparisons use cached remote-tracking refs from each repository's last fetch. Say so, and never fetch across the fleet without explicit approval. `tags` instead queries configured remotes live with `git ls-remote --tags`; a failed query leaves tag existence unknown, not absent.

## When a machine-wide run exits 5 or 3

1. On exit `5` from `--sweep`, `tags`, `branches` or dry-run `prune`, read `.Discovery` first: it already audited the discovered repositories and names missing search paths and incompletely searched roots. On exit `3` (for example `prune --apply`), `git-wizard --scan-only > paths.txt` prints what discovery can see (`--scan-only` exits `5` on partial discovery and `1` when discovery is unusable). It always scans all configured search roots, whatever `--filter` says, and with `--no-mft` that can take many minutes.
2. Check coverage: confirm the repositories you expect are in the list. Discovery that cannot enter part of a drive omits everything under it without saying so in stdout. If any are missing, add them yourself from a bounded listing of directories that contain `.git`.
3. Rerun with `--paths paths.txt`. A `--paths` run never returns `3`, so its exit `0` says nothing about repositories missing from the list.
4. State in the answer which roots were covered and which were not.

## Interpreting prune

Prune compares against the default branch of the remote named `origin`. Where `origin` is a mirror or deploy target and work lands on another remote, run that repository on its own with `--base <remote>/<branch>` (for example `--base gitea/main`); otherwise no merge tier may match work landed there. A repository with no `origin` is not an error: prune silently falls back to the local default branch, and a stale `origin` is compared as is. Check `git remote -v` and pass `--base <forge-remote>/<default-branch>`. Under `--base`, repositories without that remote (often submodules) appear under `Errors` with "Base branch ... was not found": expected, so rerun them on their own with their own remote.

Candidate fields: `Repository`, `Kind`, `Name`, `Sha`, `Action`, `SkipReason`, `MergedBy`. `Action` is `would-delete` or `skipped`; skipped candidates carry `SkipReason`. `MergedBy` (`ancestor`, `patch-id`, `squash` or `content`) records the merge tier that matched the base branch, skipped or not.

| Candidate | Meaning | Next step |
| --- | --- | --- |
| `would-delete` | Landed; `prune --apply` would delete it | List it for approval |
| skipped `checked-out-in-worktree` with `MergedBy` | Landed, or brand new, and held by a linked worktree | Stale only if the worktree is idle: see "Cleaning up worktrees" |
| skipped `checked-out` with `MergedBy` | Landed, checked out in a main checkout | Switch that checkout to the base branch first, after approval |
| any skip without `MergedBy` (`not-merged` when no checkout holds the branch, otherwise a checked-out reason) | No merge tier matched | Not proof of unmerged work: see below |
| skipped `base-branch` | The default branch itself | Ignore |

Per-repository counts: `jq -r '.Candidates[] | [.Repository, .Action, (.SkipReason // "-"), (.MergedBy // "-")] | @tsv' prune.json | sort | uniq -c`. Match Windows paths with `test("name$")`; backslashes break `==` in shell-quoted jq. On Windows `jq -r` ends lines with CRLF, so a value used in a loop, a git argument or a URL carries a trailing carriage return: pipe through `tr -d '\r'` or use `jq -b -r`.

### A missing `MergedBy` is conservative

A squash merge can be missed, particularly when later base changes defeat the content comparison. Before calling it unmerged work, find its pull request on the forge. `git remote -v` shows which remote points at the forge that hosts the pull requests; take the owner and repository from its URL. The API lives at the forge's web address; the host in an SSH URL can be a local alias for it, so take the web address from another remote of the same forge or ask the owner. Anonymous GETs may or may not work; try one before asking for a token. A repository with no remote on a forge you can query is reported as unchecked and its branches are kept.

1. Search closed pull requests by keyword. Gitea: `GET /api/v1/repos/{owner}/{repo}/issues?type=pulls&state=closed&q=<words>`; the `pulls` list endpoint ignores `q`. Use one distinctive word or hyphenated token per query, taken from a commit subject in `git log <default-branch>..<branch> --format=%s` or from the branch name; several words together often return nothing, and a bare number matches every pull request that mentions it. Skip generated subjects such as report regenerations. Try at least three different tokens before concluding there is no pull request.
2. Read the merged flag (Gitea: `.pull_request.merged`). A closed pull request that was not merged means the work did not land.
3. Fetch the pull request (Gitea: `GET /api/v1/repos/{owner}/{repo}/pulls/{number}`). Verify that its base repository and base branch match the intended comparison target; a merge into another repository or branch proves nothing about the selected base. Keep the branch unchecked unless the target matches or integration into that base is independently verified.
4. Check that the branch tip is one of the pull request's commits (Gitea: the `sha` values from `GET /api/v1/repos/{owner}/{repo}/pulls/{number}/commits`; the forge caps the page size whatever `limit` asks for, so request `page=1`, `page=2` and so on until a page comes back empty). The tip is often not the head: review fixes pushed from elsewhere leave the local branch a few commits behind the merged pull request, and that still counts as landed. A tip that is not among the commits means the local branch holds work, or a rewrite, that the forge never merged in that form: keep it.

Do not look up by head branch name or by the tip commit alone. Forges often rewrite the head branch to `refs/pull/N/head` after merge, and a squash merge leaves the tip outside the base branch's history.

Fetch each merged pull request's commit SHAs once per (forge, owner, repository, pull request number). Test branch tips against that pull request's set; one large pull request often accounts for many branches. A merged pull request into the intended base that contains the branch tip settles it as landed, even if an open pull request shares the branch name. Anything less means keep the branch and report why: "no pull request found, N tokens tried", "closed unmerged", "wrong pull request target", "tip not in pull request N", or "open pull request N" when a search with `state=open` finds one.

## Cleaning up worktrees

This workflow is report-only until the owner approves the exact worktree paths for removal.

1. Run `prune` as a dry run and inspect candidates skipped as `checked-out-in-worktree`. For those without `MergedBy`, check the forge as above.
2. Keep worktrees whose branch tip equals the base tip, whose branch has no commits of its own, or whose files changed recently; an ancestor match alone does not mean a worktree is idle. In each candidate worktree, run `git ls-files -v`; any lowercase entry tag (`assume-unchanged`) or `S` tag (`skip-worktree`) means keep it report-only, even if status looks clean. Do not clear those flags to qualify it for removal. Also run `git status --porcelain --ignored=matching --untracked-files=all` and require exit 0 and empty output. If either inspection fails or you cannot verify that local files are preserved, keep the worktree.
3. Present the exact remaining paths. After the owner approves them, repeat both inspections and remove only paths that still pass, using `git worktree remove <path>` without `--force`. The branch survives.
4. Rerun the scoped `prune` dry run and report each branch's new status. A forge-confirmed branch can still be skipped as `not-merged`.
5. Exclude off-limits repositories in the command itself. Check the full dry run, including candidates from submodules. If the command cannot exclude an off-limits repository, rows were hidden for approval, or the owner selected only some candidates, do not offer bulk apply. Only after the owner approves bulk deletion throughout the scope shown in the full preview, run `prune --apply` with the same scope, base and kind options. Apply recomputes every eligible candidate in that scope, prints a restore command per deleted branch and archives every stash before dropping it.

`git worktree list` is the source of truth. Compare the `<repo>-worktrees` folders on disk, or any other layout such as an in-repository `.worktrees` folder, with it. A folder git does not list is an orphan (its `.git` file points at an admin directory that is gone): report it, and never delete it without the owner.

A detached worktree can hold commits no ref reaches. Check `git branch -a --contains HEAD` before proposing its removal.

## Archiving unpushed work

To bundle affected repositories for transfer before travel or a rebuild, follow `references/reaping.md`. Only do this when asked.

## Common mistakes

- Treating empty stdout as "nothing found" without reading the exit code.
- Trusting an exit `0` from a `--paths` run without checking the list covered the repositories in question.
- Treating a skip without `MergedBy` as unmerged work without checking the forge.
- Treating `MergedBy: ancestor` on a worktree-held branch as stale when the branch simply has no commits yet.
- Treating zero findings as proof the remote is current.
- Parsing the ordinary report when `--sweep`, `branches` or `prune` answers the question directly.
- Mixing stderr into the JSON over SSH.

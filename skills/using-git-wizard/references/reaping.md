# Reaping affected repositories

Create a recovery archive only when the user asks. The sweep JSON is the manifest; keep it beside the archive.

For each repository the sweep lists with dirty files, unpushed branches, detached HEAD commits or stashes, create a collision-free directory under one staging directory, then run:

```bash
repo=/absolute/path/to/repository
dest=/path/to/staging/unique-repository-id
mkdir -p "$dest"
printf '%s\n' "$repo" > "$dest/source-path.txt"
git -C "$repo" bundle create "$dest/repository.bundle" --all
git -C "$repo" bundle verify "$dest/repository.bundle"
git -C "$repo" diff --binary HEAD -- . > "$dest/tracked.patch"
```

A bare repository has no working tree: skip the patch for it. `--all` makes the bundle self-contained and includes `HEAD`, local branches and `refs/stash`; it may also include remote refs and prerequisite history. If the repository has no refs, omit the bundle and record that fact. The patch includes staged and unstaged tracked changes and excludes untracked files, so say that untracked files are not protected.

After staging every repository, create one transfer artifact:

```bash
tar -C /path/to/staging -czf git-sweep-recovery.tar.gz .
```

Do not delete, reset, stash or otherwise change the source repositories after reaping.

## Report shape

Report a table with host, repository path, dirty tracked files, unpushed branches as `name (N commits)`, detached HEAD commit count, stash count and error. Omit clean repositories, and say explicitly when a host is clean.

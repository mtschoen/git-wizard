using LibGit2Sharp;

namespace GitWizard;

/// <summary>
/// Linked worktrees share branches and stashes with their main checkout, so whole-repository
/// scans (branch inventory, prune) should visit each shared git directory once.
/// </summary>
static class SharedGitDirectories
{
    static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// Keep one path per shared git directory, in ordinal order: the main checkout when it is
    /// listed, else the first linked worktree. Paths that are not repositories are dropped; a path
    /// that fails to open is kept so the caller's scan reports the error for it.
    /// </summary>
    internal static List<string> OnePathPerCommonDirectory(IEnumerable<string> repositoryPaths)
    {
        var chosen = new Dictionary<string, (string Path, bool IsMain)>(PathComparer);
        var unreadable = new List<string>();
        foreach (var path in new SortedSet<string>(repositoryPaths, PathComparer))
        {
            try
            {
                if (!Repository.IsValid(path))
                {
                    continue;
                }

                using var repository = new Repository(path);
                var (commonDirectory, isMain) = ResolveCommonDirectory(repository);
                if (!chosen.TryGetValue(commonDirectory, out var existing) || (isMain && !existing.IsMain))
                {
                    chosen[commonDirectory] = (path, isMain);
                }
            }
            catch (Exception exception)
            {
                GitWizardLog.LogException(exception, $"Exception resolving the git directory of {path}");
                unreadable.Add(path);
            }
        }

        return chosen.Values.Select(entry => entry.Path).Concat(unreadable).Order(StringComparer.Ordinal).ToList();
    }

    // LibGit2Sharp exposes only Info.Path: the common git directory for the main worktree, or
    // <common>/worktrees/<name>/ for a linked worktree. A linked worktree's gitdir holds a
    // `commondir` file naming the common directory (relative to the gitdir, usually "../..", or
    // absolute), which is git's own answer and does not misfire on a checkout that merely lives
    // under a directory named "worktrees". Returns the full OS path without a trailing separator
    // and whether the repository is the main checkout (no `commondir` file).
    internal static (string Path, bool IsMain) ResolveCommonDirectory(Repository repository)
    {
        var gitDirectory = Path.GetFullPath(repository.Info.Path);
        var commonDirectoryFile = Path.Combine(gitDirectory, "commondir");
        if (!File.Exists(commonDirectoryFile))
        {
            return (gitDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), true);
        }

        var target = File.ReadAllText(commonDirectoryFile).Trim();
        return (Path.GetFullPath(Path.Combine(gitDirectory, target))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), false);
    }

    internal static Configuration? OpenCommonConfiguration(Repository repository)
    {
        // LibGit2Sharp 0.32.0 installs <Info.Path>/config on first access to Repository.Config.
        // Open the shared config separately so a linked worktree keeps its remotes and upstreams.
        var configPath = Path.Combine(ResolveCommonDirectory(repository).Path, "config");
        return File.Exists(configPath) ? Configuration.BuildFrom(configPath) : null;
    }

    internal static Repository? OpenCommonHistoryIfShallow(Repository repository)
    {
        // LibGit2Sharp does not read <commondir>/shallow through a linked worktree handle, so
        // walking commits on that handle fails with NotFoundException at the shallow boundary.
        var (commonDirectory, isMain) = ResolveCommonDirectory(repository);
        return !isMain && File.Exists(Path.Combine(commonDirectory, "shallow"))
            ? new Repository(commonDirectory)
            : null;
    }
}

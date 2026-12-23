using GitWizard;

namespace GitWizardUI.ViewModels;

static class RepositoryGroupKeys
{
    internal static Dictionary<string, List<RepositoryNodeViewModel>> GroupRepositories(
        List<RepositoryNodeViewModel> repositories, GroupMode mode)
    {
        var groups = new Dictionary<string, List<RepositoryNodeViewModel>>();
        foreach (var repo in repositories)
        {
            var keys = GetGroupKeys(repo, mode);
            foreach (var key in keys)
            {
                if (!groups.TryGetValue(key, out var list))
                {
                    list = [];
                    groups[key] = list;
                }

                list.Add(repo);
            }
        }

        return groups;
    }

    internal static List<string> GetGroupKeys(RepositoryNodeViewModel repository, GroupMode mode)
    {
        switch (mode)
        {
            case GroupMode.Drive:
                var path = repository.WorkingDirectory;
                if (string.IsNullOrEmpty(path))
                {
                    return ["(unknown)"];
                }

                var root = Path.GetPathRoot(path);
                return [string.IsNullOrEmpty(root) ? "(unknown)" : NormalizeDriveGroupKey(root)];
            case GroupMode.RemoteUrl:
                var urls = repository.Repository.RemoteUrls;
                // Normalize remote URLs for grouping (strip .git suffix, normalize casing).
                return urls.Count == 0
                    ? ["(no remote)"]
                    : [.. urls.Select(NormalizeRemoteUrl).Distinct()];
            case GroupMode.None:
            default:
                return ["(unknown)"];
        }
    }

    // Repository paths can arrive with different drive-letter casing, so the
    // drive-root group key must be normalized to one case - otherwise "c:\" and "C:\" become
    // separate groups for what is the same drive. Path.GetPathRoot returns "/" unchanged on
    // Unix, so this is a no-op there.
    static string NormalizeDriveGroupKey(string root) => root.ToUpperInvariant();

    internal static string NormalizeRemoteUrl(string url)
    {
        url = url.Trim();
        if (url.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            url = url[..^4];
        }

        // Normalize SSH URLs (git@github.com:user/repo) to match HTTPS style for grouping
        if (!url.StartsWith("git@", StringComparison.OrdinalIgnoreCase))
        {
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                url = url[8..];
            }
            else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                url = url[7..];
            }

            return url.ToLowerInvariant();
        }

        var colonIndex = url.AsSpan().IndexOf(':');
        if (colonIndex <= 0)
        {
            return url.ToLowerInvariant();
        }

        var host = url[4..colonIndex];
        var path = url[(colonIndex + 1)..];
        return $"{host}/{path}".ToLowerInvariant();
    }

    // A shared remote only says two paths are clones of one project. It is a rename when the old
    // directory is also gone; a repository that is still there has merely failed, or has a sibling.
    // A case-insensitive file system still answers for the old spelling after a case-only rename, so
    // an old path the disk no longer spells that way may match its own new spelling, and nothing else.
    internal static string? FindRenamedRepo(GitWizardRepository erroredRepository, string oldPath,
        IReadOnlyDictionary<string, GitWizardRepository> healthyRepositories)
    {
        var oldDirectoryExists = Directory.Exists(oldPath);
        if (oldDirectoryExists && IsSpelledAsOnDisk(oldPath))
        {
            return null;
        }

        foreach (var (remoteUrl, sshTarget) in erroredRepository.RenameRemotes)
        {
            var normalizedRemote = NormalizeRemoteUrl(remoteUrl);

            foreach (var (path, healthyRepo) in healthyRepositories)
            {
                if (path == oldPath || (oldDirectoryExists && !IsNewSpellingOf(path, oldPath)))
                {
                    continue;
                }

                foreach (var (healthyRemote, healthyTarget) in healthyRepo.RenameRemotes)
                {
                    if (sshTarget == healthyTarget && NormalizeRemoteUrl(healthyRemote) == normalizedRemote)
                    {
                        return path;
                    }
                }
            }
        }

        return null;
    }

    static bool IsNewSpellingOf(string path, string oldPath) =>
        string.Equals(path, oldPath, StringComparison.OrdinalIgnoreCase) && IsSpelledAsOnDisk(path);

    // Compares the last segment with the name its parent directory lists. A path that cannot be
    // checked (a drive root, an unlistable parent) counts as current, which keeps the repository.
    static bool IsSpelledAsOnDisk(string path)
    {
        var trimmedPath = Path.TrimEndingDirectorySeparator(path);
        var parent = Path.GetDirectoryName(trimmedPath);
        var name = Path.GetFileName(trimmedPath);
        if (string.IsNullOrEmpty(parent) || name.Length == 0)
        {
            return true;
        }

        try
        {
            return new DirectoryInfo(parent).EnumerateDirectories(name)
                .Any(directory => string.Equals(directory.Name, name, StringComparison.Ordinal));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            GitWizardLog.LogException(exception, $"Could not list {parent} to check how {name} is spelled.");
            return true;
        }
    }
}

namespace GitWizard;

/// <summary>
/// Git's own record of fetching: <c>FETCH_HEAD</c>, rewritten by every fetch and pull. A fetch
/// that retrieves nothing leaves it empty, so only a non-empty file dates a successful fetch.
/// Linked worktrees share remote-tracking refs but each writes its own file, so the newest counts.
/// </summary>
static class GitDirectoryFetchRecord
{
    const string FileName = "FETCH_HEAD";

    /// <summary>Where the refs live: a linked worktree's own git directory only points there, through <c>commondir</c>.</summary>
    internal static string CommonGitDirectory(string gitDirectory)
    {
        var marker = Path.Combine(gitDirectory, "commondir");
        var common = File.Exists(marker)
            ? Path.GetFullPath(File.ReadAllText(marker).Trim(), gitDirectory)
            : gitDirectory;
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(common));
    }

    /// <summary>When git last fetched into the repository, or null when it has no record of one.</summary>
    internal static DateTimeOffset? LastFetchUtc(string commonGitDirectory)
    {
        var records = new List<string> { Path.Combine(commonGitDirectory, FileName) };
        var worktrees = Path.Combine(commonGitDirectory, "worktrees");
        if (Directory.Exists(worktrees))
        {
            records.AddRange(Directory.EnumerateDirectories(worktrees)
                .Select(directory => Path.Combine(directory, FileName)));
        }

        DateTimeOffset? newest = null;
        foreach (var record in records.Select(path => new FileInfo(path)))
        {
            if (record is { Exists: true, Length: > 0 } &&
                (newest is null || record.LastWriteTimeUtc > newest.Value.UtcDateTime))
            {
                newest = new DateTimeOffset(record.LastWriteTimeUtc, TimeSpan.Zero);
            }
        }

        return newest;
    }
}

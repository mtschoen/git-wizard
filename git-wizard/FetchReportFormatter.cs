namespace GitWizard.CLI;

/// <summary>
/// How fresh the text report's remote comparisons are: submodules behind their upstream and the
/// age of the oldest fetch. Covers submodules and linked worktrees, which the attention list does
/// not; failed fetches are already reported through <see cref="RepositoryHealthFindings"/>.
/// </summary>
static class FetchReportFormatter
{
    readonly record struct Entry(string Path, GitWizardRepository Repository, int SubmoduleBehindCount);

    internal static void Write(TextWriter writer, GitWizardReport report, TimeProvider timeProvider)
    {
        var entries = Entries(report).ToList();
        foreach (var (path, _, submoduleBehindCount) in entries)
        {
            if (submoduleBehindCount > 0)
            {
                writer.WriteLine($"{path}: submodule behind-remote by {submoduleBehindCount}");
            }
        }

        WriteAge(writer, entries.Where(entry => entry.Repository.RemoteUrls.Count > 0).ToList(), timeProvider);
    }

    // One line for the whole report: the oldest comparison bounds how stale any answer can be.
    static void WriteAge(TextWriter writer, List<Entry> withRemotes, TimeProvider timeProvider)
    {
        if (withRemotes.Count == 0)
        {
            return;
        }

        var parts = new List<string>();
        var dated = withRemotes.Where(entry => entry.Repository.LastFetchTime != null).ToList();
        if (dated.Count > 0)
        {
            var oldest = dated.MinBy(entry => entry.Repository.LastFetchTime);
            var age = timeProvider.GetUtcNow() - oldest.Repository.LastFetchTime.GetValueOrDefault();
            parts.Add($"oldest {Describe(age)} ({oldest.Path})");
        }

        if (dated.Count < withRemotes.Count)
        {
            parts.Add($"unknown for {withRemotes.Count - dated.Count} of {withRemotes.Count}");
        }

        writer.WriteLine($"Last fetch: {string.Join("; ", parts)}");
    }

    static string Describe(TimeSpan age)
    {
        if (age < TimeSpan.FromMinutes(1))
        {
            return "less than a minute ago";
        }

        var (count, unit) = age switch
        {
            { TotalHours: < 1 } => ((int)age.TotalMinutes, "minute"),
            { TotalDays: < 1 } => ((int)age.TotalHours, "hour"),
            _ => ((int)age.TotalDays, "day")
        };
        return $"{count} {unit}{(count == 1 ? string.Empty : "s")} ago";
    }

    static IEnumerable<Entry> Entries(GitWizardReport report) =>
        report.Repositories.SelectMany(pair => Entries(pair.Key, pair.Value));

    static IEnumerable<Entry> Entries(string path, GitWizardRepository repository, int submoduleBehindCount = 0)
    {
        yield return new Entry(path, repository, submoduleBehindCount);

        // A detached checkout has no tracked branch. Its parent compares the pinned commit to upstream.
        var behindUpstreamByPath = repository.SubmoduleHealth
            .Where(pair => pair.Value.BehindUpstreamCount > 0)
            .ToDictionary(
                pair => GitWizardRepository.SubmoduleKey(repository.WorkingDirectory ?? path, pair.Key),
                pair => pair.Value.BehindUpstreamCount, StringComparer.Ordinal);
        var submodules = (repository.Submodules ?? []).SelectMany(pair => pair.Value is null ? [] :
            Entries(pair.Key, pair.Value, Math.Max(pair.Value.BehindRemoteCount, behindUpstreamByPath.GetValueOrDefault(pair.Key))));
        var worktrees = (repository.Worktrees ?? []).SelectMany(pair =>
            pair.Value is null ? [] : Entries(pair.Key, pair.Value));
        var children = submodules.Concat(worktrees);
        foreach (var child in children)
        {
            yield return child;
        }
    }
}

using LibGit2Sharp;

namespace GitWizard;

/// <summary>
/// The remote-tracking refs whose branch is gone from the remote. A fetch without prune keeps such
/// a ref, so it proves nothing about what the remote holds. Git itself answers which they are
/// (<c>git remote prune --dry-run</c>, which follows each remote's refspecs and deletes nothing),
/// at the cost of one more round trip per remote.
/// </summary>
static class DeletedRemoteBranches
{
    const int TimeoutMilliseconds = 60_000;
    const string StaleLinePrefix = " * [would prune] ";

    /// <summary>
    /// Ask every remote a fetch of all remotes covers. Returns the deleted refs by canonical name, each
    /// with the commit it still points at, or null when git could not tell.
    /// </summary>
    internal static IReadOnlyDictionary<string, string>? Find(string workingDirectory, FetchPrompting prompting,
        Func<string, int, string[], GitCliResult>? runGit = null)
    {
        var run = runGit ?? Runner(prompting);
        using var repository = new Repository(workingDirectory);
        var remotes = repository.Network.Remotes.Select(remote => remote.Name)
            .Except(SkippedByFetchAll(workingDirectory), StringComparer.Ordinal)
            .ToArray();
        var deleted = new Dictionary<string, string>(StringComparer.Ordinal);
        if (remotes.Length == 0)
        {
            return deleted;
        }

        var result = run(workingDirectory, TimeoutMilliseconds, ["remote", "prune", "--dry-run", .. remotes]);
        if (!result.Succeeded)
        {
            return null;
        }

        foreach (var line in result.Output.Split('\n'))
        {
            if (!line.StartsWith(StaleLinePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            // Git drops "refs/remotes/" from the name and keeps any other namespace whole.
            var name = line[StaleLinePrefix.Length..].TrimEnd('\r');
            var canonicalName = name.StartsWith("refs/", StringComparison.Ordinal) ? name : "refs/remotes/" + name;
            if (repository.Refs[canonicalName]?.ResolveToDirectReference() is { } reference)
            {
                deleted[canonicalName] = reference.TargetIdentifier;
            }
        }

        return deleted;
    }

    static Func<string, int, string[], GitCliResult> Runner(FetchPrompting prompting) =>
        (workingDirectory, timeout, arguments) =>
            GitCli.RunRemoteQuery(workingDirectory, timeout, prompting, arguments);

    // "git fetch --all" leaves these remotes alone, so their being unreachable is not a failure here.
    static IEnumerable<string> SkippedByFetchAll(string workingDirectory)
    {
        // Exits non-zero when nothing matches, which leaves the output empty.
        var configured = GitCli.RunRemoteQuery(workingDirectory, TimeoutMilliseconds, FetchPrompting.Interactive,
            ["config", "--type=bool", "--get-regexp", @"^remote\..*\.skip(fetchall|defaultupdate)$"]);
        foreach (var line in configured.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.LastIndexOf(' ');
            if (separator > 0 && line[(separator + 1)..].TrimEnd('\r') == "true")
            {
                var key = line[..separator];
                yield return key["remote.".Length..key.LastIndexOf('.')];
            }
        }
    }
}

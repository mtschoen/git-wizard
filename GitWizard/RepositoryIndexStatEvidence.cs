using System.Text.RegularExpressions;
using LibGit2Sharp;

namespace GitWizard;

internal static partial class RepositoryIndexStatEvidence
{
    // One stat-dirty file with unchanged content is direct evidence of a stale cache.
    const int MinimumStaleStatEntries = 1;

    // Raw diff-files output: two regular-file modes, two object IDs, status, then a NUL-delimited path.
    [GeneratedRegex(@"(?:\A|\x00):100[0-7]{3} 100[0-7]{3} [0-9a-f]+ [0-9a-f]+ M\x00([^\x00]+)(?=\x00)")]
    private static partial Regex ModifiedFilePattern();

    // Porcelain v1 has one status column each for the index and the working tree.
    [GeneratedRegex(@"(?:\A|\x00)[^\x00][^ \x00] ([^\x00]+)(?=\x00)")]
    private static partial Regex WorkingTreeChangePattern();

    internal static bool HasStaleEntries(Repository repository, bool? splitIndex)
    {
        if (splitIndex ?? SplitRepositoryIndex.IsUnsupported(repository))
        {
            return HasSplitIndexStaleEntries(repository);
        }

        // IndexEntry does not expose stat fields. Git handles index versions, split
        // indexes and stat matching; -0/--no-renames/--diff-filter=M limits candidates
        // to modified working-tree entries without refreshing or writing the index.
        var result = GitCli.RunStatus(repository, "--no-optional-locks", "diff-files",
            "-0", "--name-only", "-z", "--no-renames", "--no-ext-diff", "--ignore-submodules=all",
            "--diff-filter=M", "--");
        if (!result.Succeeded)
        {
            return false;
        }

        var staleEntries = 0;
        foreach (var path in result.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = repository.Index[path];
            if (entry == null || entry.StageLevel != StageLevel.Staged ||
                entry.Mode is not (Mode.NonExecutableFile or Mode.ExecutableFile))
            {
                continue;
            }

            try
            {
                using var working = File.OpenRead(Path.Combine(repository.Info.WorkingDirectory, path));
                var blob = repository.Lookup<Blob>(entry.Id);
                if (blob == null)
                {
                    continue;
                }

                // Compare checkout-filtered bytes, so CRLF normalization does not
                // turn unchanged content into a real edit or write an object.
                using var indexed = blob.GetContentStream(new FilteringOptions(path));
                if (ContentMatches(indexed, working) && ++staleEntries >= MinimumStaleStatEntries)
                {
                    return true;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or LibGit2SharpException)
            {
                // A missing/unreadable file or blob is not unchanged-content evidence.
            }
        }

        return false;
    }

    static bool HasSplitIndexStaleEntries(Repository repository)
    {
        // -0 excludes diffs against conflict stages. Unlike diff-files, status verifies
        // content with Git's filters. LibGit2Sharp's checkout filters reopen the index.
        var diff = GitCli.RunStatus(repository, "--no-optional-locks", "diff-files", "-0", "--raw",
            "-z", "--no-renames", "--no-ext-diff", "--ignore-submodules=all", "--diff-filter=M", "--");
        var candidates = ModifiedFilePattern().Matches(diff.Output);
        if (!diff.Succeeded || candidates.Count == 0)
        {
            return false;
        }

        var status = GitCli.RunStatus(repository, "--no-optional-locks", "status", "--porcelain=v1",
            "-z", "--no-renames", "--untracked-files=no", "--ignore-submodules=all");
        if (!status.Succeeded)
        {
            return false;
        }

        var changedPaths = WorkingTreeChangePattern().Matches(status.Output)
            .Select(match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        return candidates.Any(match => !changedPaths.Contains(match.Groups[1].Value));
    }

    static bool ContentMatches(Stream indexed, Stream working)
    {
        Span<byte> indexedBytes = stackalloc byte[4096];
        Span<byte> workingBytes = stackalloc byte[4096];
        while (true)
        {
            var indexedLength = indexed.ReadAtLeast(indexedBytes, indexedBytes.Length, throwOnEndOfStream: false);
            var workingLength = working.ReadAtLeast(workingBytes, workingBytes.Length, throwOnEndOfStream: false);
            if (indexedLength != workingLength ||
                !indexedBytes[..indexedLength].SequenceEqual(workingBytes[..workingLength]))
            {
                return false;
            }

            if (indexedLength == 0)
            {
                return true;
            }
        }
    }
}

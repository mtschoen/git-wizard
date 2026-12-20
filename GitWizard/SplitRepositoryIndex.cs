using System.Text.RegularExpressions;
using LibGit2Sharp;

namespace GitWizard;

internal sealed partial class SplitRepositoryIndex(ILookup<string, Match> gitlinks, StringComparer pathComparer)
{
    // libgit2 src/libgit2/index.c, read_extension: unknown mandatory index extensions.
    const string UnsupportedLinkExtension = "unsupported mandatory extension: 'link'";

    internal static bool IsUnsupported(Repository repository)
    {
        try
        {
            _ = repository.Index;
            return false;
        }
        catch (LibGit2SharpException exception) when (IsUnsupported(exception))
        {
            return true;
        }
    }

    internal static bool IsUnsupported(LibGit2SharpException exception) =>
        exception.Message == UnsupportedLinkExtension;

    // SHA-1 git ls-files --stage -z: mode, object ID, stage, tab, then the verbatim path.
    // SHA-256 repository support is tracked in issue 493.
    [GeneratedRegex(@"(?:\A|\x00)160000 ([0-9a-f]{40}) ([0-3])\t([^\x00]+)(?=\x00)")]
    private static partial Regex GitlinkPattern();

    [GeneratedRegex(@"(?:\A|\x00)160000 commit [0-9a-f]{40}\t([^\x00]+)(?=\x00)")]
    private static partial Regex HeadGitlinkPattern();

    internal static SplitRepositoryIndex Read(Repository repository)
    {
        var result = GitCli.RunStatus(repository, "--no-optional-locks", "ls-files", "--stage", "-z");
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("Git could not read the split index (ls-files --stage).");
        }

        var ignoreCase = GitCli.RunQuiet(repository, "config", "--type=bool", "--get", "core.ignorecase");
        var comparer = ignoreCase.Succeeded && ignoreCase.Output.Trim() == "true"
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        return new SplitRepositoryIndex(GitlinkPattern().Matches(result.Output)
            .ToLookup(match => match.Groups[3].Value, comparer), comparer);
    }

    internal StringComparer PathComparer { get; } = pathComparer;

    internal IEnumerable<string> GitlinkPaths => gitlinks.Select(group => group.Key);

    internal string? GetGitlinkPath(string path) => gitlinks[path].FirstOrDefault()?.Groups[3].Value;

    internal (string? Path, ObjectId? Commit) GetGitlink(string path)
    {
        // ls-files sorts entries at a path by stage. A conflict has no stage zero.
        var match = gitlinks[path].FirstOrDefault();
        return match == null
            ? default
            : (match.Groups[3].Value, match.Groups[2].ValueSpan[0] == '0' ? new ObjectId(match.Groups[1].Value) : null);
    }

    internal static IEnumerable<string> ReadHeadGitlinkPaths(Repository repository)
    {
        if (repository.Head.Tip == null)
        {
            return [];
        }

        var result = GitCli.RunStatus(repository, "ls-tree", "-r", "-z", "HEAD");
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("Git could not read gitlinks from HEAD (ls-tree).");
        }

        return HeadGitlinkPattern().Matches(result.Output).Select(match => match.Groups[1].Value);
    }
}

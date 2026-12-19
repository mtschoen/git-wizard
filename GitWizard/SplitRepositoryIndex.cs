using System.Text.RegularExpressions;
using LibGit2Sharp;

namespace GitWizard;

internal sealed partial class SplitRepositoryIndex(ILookup<string, Match> gitlinks)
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
        catch (LibGit2SharpException exception) when (exception.Message == UnsupportedLinkExtension)
        {
            return true;
        }
    }

    // git ls-files --stage -z: mode, object ID, stage, tab, then the verbatim path.
    [GeneratedRegex(@"(?:\A|\x00)160000 ([0-9a-f]{40}) ([0-3])\t([^\x00]+)(?=\x00)")]
    private static partial Regex GitlinkPattern();

    internal static SplitRepositoryIndex Read(Repository repository)
    {
        var result = GitCli.RunStatus(repository, "--no-optional-locks", "ls-files", "--stage", "-z");
        if (!result.Succeeded)
        {
            throw new InvalidOperationException("Git could not read the split index (ls-files --stage).");
        }

        return new SplitRepositoryIndex(GitlinkPattern().Matches(result.Output)
            .ToLookup(match => match.Groups[3].Value, StringComparer.Ordinal));
    }

    internal IEnumerable<string> GitlinkPaths => gitlinks.Select(group => group.Key);

    internal ObjectId? GetGitlink(string path)
    {
        var match = gitlinks[path].FirstOrDefault(match => match.Groups[2].ValueSpan[0] == '0');
        return match == null ? null : new ObjectId(match.Groups[1].Value);
    }
}

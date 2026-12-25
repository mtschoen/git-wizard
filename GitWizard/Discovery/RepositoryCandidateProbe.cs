
namespace GitWizard.Discovery;

public static class RepositoryCandidateProbe
{
    enum GitFileState
    {
        Absent = 0,
        Empty = 1,
        NonEmpty = 2,
        Unreadable = 3
    }

    public static bool Exists(string path, RepositoryCandidateKind kind)
    {
        if (IsInsideGitDirectory(path))
        {
            return false;
        }

        return kind switch
        {
            RepositoryCandidateKind.Ordinary => Directory.Exists(Path.Combine(path, ".git")),
            RepositoryCandidateKind.GitFile => ProbeGitFile(path) is GitFileState.NonEmpty or GitFileState.Unreadable,
            RepositoryCandidateKind.Bare => IsBareGitRepository(path),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    internal static bool IsEmptyGitFile(string path) => ProbeGitFile(path) == GitFileState.Empty;

    static GitFileState ProbeGitFile(string path)
    {
        try
        {
            var info = new FileInfo(Path.Combine(path, IndexCandidateSelector.GitEntryName));
            if (!info.Exists)
            {
                return GitFileState.Absent;
            }

            if (info.LinkTarget is not null)
            {
                if (info.ResolveLinkTarget(returnFinalTarget: true) is not FileInfo { Exists: true } target)
                {
                    return GitFileState.Absent;
                }

                info = target;
            }

            return info.Length == 0 ? GitFileState.Empty : GitFileState.NonEmpty;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return GitFileState.Absent;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return GitFileState.Unreadable;
        }
    }

    internal static bool ExistsAny(Func<string, RepositoryCandidateKind, bool> probe, string path) =>
        probe(path, RepositoryCandidateKind.Ordinary) ||
        probe(path, RepositoryCandidateKind.GitFile) ||
        probe(path, RepositoryCandidateKind.Bare);

    internal static bool IsInsideGitDirectory(string path) =>
        WatchPath.Parse(path).Comparison.Split('/').Any(segment =>
            string.Equals(segment, IndexCandidateSelector.GitEntryName, StringComparison.OrdinalIgnoreCase));

    static bool IsBareGitRepository(string path) =>
        File.Exists(Path.Combine(path, "HEAD")) &&
        Directory.Exists(Path.Combine(path, "objects")) &&
        Directory.Exists(Path.Combine(path, "refs"));
}


namespace GitWizard.Discovery;

public static class RepositoryCandidateProbe
{
    public static bool Exists(string path, RepositoryCandidateKind kind)
    {
        if (IsInsideGitDirectory(path))
        {
            return false;
        }

        return kind switch
        {
            RepositoryCandidateKind.Ordinary => Directory.Exists(Path.Combine(path, ".git")),
            RepositoryCandidateKind.GitFile => File.Exists(Path.Combine(path, ".git")),
            RepositoryCandidateKind.Bare => IsBareGitRepository(path),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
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

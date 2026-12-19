using GitWizard.Discovery;

namespace GitWizard.Watch;

public sealed partial class RepositoryChangeFilter
{
    string? GetCreatedBareCandidateRoot(WatchPath path)
    {
        if (!path.TryGetBareRepositoryCandidate(out var candidate) ||
            RepositoryCandidateProbe.IsInsideGitDirectory(candidate.Original) ||
            !AdmitsNewRoot(candidate))
        {
            return null;
        }

        return candidate.Original;
    }
}

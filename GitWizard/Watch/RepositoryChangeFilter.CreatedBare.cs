using System.Diagnostics.CodeAnalysis;
using GitWizard.Discovery;

namespace GitWizard.Watch;

public sealed partial class RepositoryChangeFilter
{
    internal bool TryClassifyCreatedBareCandidate(WatchPath path, [NotNullWhen(true)] out string? candidateRoot)
    {
        candidateRoot = null;
        if (!path.TryGetBareRepositoryCandidate(out var candidate) ||
            RepositoryCandidateProbe.IsInsideGitDirectory(candidate.Original) ||
            !AdmitsNewRoot(candidate))
        {
            return false;
        }

        candidateRoot = candidate.Original;
        return true;
    }
}

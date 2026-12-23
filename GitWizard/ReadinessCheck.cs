namespace GitWizard;

public enum ReadinessVerdict
{
    Ready = 0,
    NotReady = 1,
    Unknown = 2,
}

/// <summary>One thing that keeps a checkout from being ready; <paramref name="IsUnknown"/> marks a check that could not be made.</summary>
public sealed record ReadinessReason(bool IsUnknown, string Description);

public sealed record ReadinessResult(ReadinessVerdict Verdict, IReadOnlyList<ReadinessReason> Reasons);

/// <summary>
/// Answers "is this checkout ready to ship?" for one working directory. Ready means exactly
/// <see cref="GitWizardRepository.IsPublishReady"/> after a fetch; every way of missing it is named.
/// </summary>
public static class ReadinessCheck
{
    const string NotPushed = "HEAD is not on any remote-tracking branch (not pushed)";

    /// <summary>Fetch the checkout and its submodules and judge it. Nothing is saved.</summary>
    public static ReadinessResult Run(string path, FetchPrompting prompting, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(path))
        {
            return new ReadinessResult(ReadinessVerdict.Unknown, [new ReadinessReason(true, "unknown (path does not exist)")]);
        }

        var repository = new GitWizardRepository(path);
        _ = repository.RefreshWithOutcome(fetchRemotes: true, computeLocalCommitCount: false,
            sizeContext: new GitWizardRepositoryRefreshContext(null, cancellationToken, new FetchSession(prompting)));
        return Evaluate(repository);
    }

    /// <summary>
    /// Judge an already refreshed checkout. Its other linked worktrees play no part. The verdict is
    /// <see cref="ReadinessVerdict.Unknown"/> only when nothing is known to be wrong.
    /// </summary>
    public static ReadinessResult Evaluate(GitWizardRepository repository)
    {
        ArgumentNullException.ThrowIfNull(repository);

        var reasons = RepositoryHealthFindings.FindInCheckout(repository)
            .Select(finding => new ReadinessReason(finding.Kind == RepositoryHealthFindingKind.Unknown, finding.Description))
            .ToList();

        // A failed status refresh leaves the fields below unset, so only the failure is reported.
        if (!repository.HasStatusError)
        {
            AddCheckoutReasons(repository, reasons);
        }

        AddUnpushedSubmodules(repository, string.Empty, reasons);

        return new ReadinessResult(Verdict(reasons), reasons);
    }

    static ReadinessVerdict Verdict(List<ReadinessReason> reasons)
    {
        if (reasons.Count == 0)
        {
            return ReadinessVerdict.Ready;
        }

        return reasons.TrueForAll(reason => reason.IsUnknown) ? ReadinessVerdict.Unknown : ReadinessVerdict.NotReady;
    }

    static void AddCheckoutReasons(GitWizardRepository repository, List<ReadinessReason> reasons)
    {
        if (repository.HasPendingChanges)
        {
            reasons.Add(new ReadinessReason(false, "uncommitted changes"));
        }

        if (!repository.IsHeadOnRemote)
        {
            reasons.Add(new ReadinessReason(false, NotPushed));
        }

        if (repository.BehindRemoteCount > 0)
        {
            reasons.Add(new ReadinessReason(false, $"behind its upstream by {repository.BehindRemoteCount} commit(s)"));
        }

        if (repository.RemoteDefaultBranch is not { } defaultBranch)
        {
            reasons.Add(new ReadinessReason(true, "unknown (the remote default branch cannot be resolved)"));
            return;
        }

        if (!repository.ContainsRemoteDefaultBranch)
        {
            reasons.Add(new ReadinessReason(false, $"HEAD does not contain the tip of the remote default branch '{defaultBranch}'"));
        }

        if (!repository.IsDetachedHead && repository.CurrentBranch != defaultBranch)
        {
            reasons.Add(new ReadinessReason(false,
                $"on branch '{repository.CurrentBranch}', which is neither the remote default branch '{defaultBranch}' nor a detached HEAD"));
        }
    }

    // submodulePath is the path, ending in '/', of the submodule being walked.
    static void AddUnpushedSubmodules(GitWizardRepository repository, string submodulePath, List<ReadinessReason> reasons)
    {
        foreach (var (path, submodule) in repository.Submodules ?? [])
        {
            if (submodule is null)
            {
                continue;
            }

            var relativePath = submodulePath + Path.GetRelativePath(repository.WorkingDirectory ?? string.Empty, path).Replace('\\', '/');
            if (!submodule.HasStatusError && !submodule.IsHeadOnRemote)
            {
                reasons.Add(new ReadinessReason(false, $"submodule {relativePath}: {NotPushed}"));
            }

            AddUnpushedSubmodules(submodule, relativePath + "/", reasons);
        }
    }
}

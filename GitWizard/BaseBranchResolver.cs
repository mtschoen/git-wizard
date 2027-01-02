using LibGit2Sharp;

namespace GitWizard;

/// <summary>
/// Chooses the branch that merge detection compares against. Remote-tracking defaults win over
/// local branches so a stale local <c>main</c> is never the comparison point while
/// <c>origin/main</c> exists.
/// </summary>
public static class BaseBranchResolver
{
    static readonly string[] DefaultNames = ["main", "master", "develop"];

    /// <summary>
    /// Resolve <paramref name="explicitName"/> when given (local branch, then
    /// <c>origin/&lt;name&gt;</c>, then any remote's <c>&lt;name&gt;</c>). Otherwise prefer the
    /// target of <c>refs/remotes/origin/HEAD</c>, then <c>origin/main</c>, <c>origin/master</c>,
    /// <c>origin/develop</c>, then local main/master/develop, then the checked-out branch.
    /// Returns null for a detached HEAD with none of those.
    /// </summary>
    public static Branch? Resolve(Repository repository, string? explicitName = null) =>
        Resolve(repository, explicitName, isOnRemote: null);

    internal static Branch? Resolve(Repository repository, Func<Branch, bool> isOnRemote) =>
        Resolve(repository, explicitName: null, isOnRemote);

    static Branch? Resolve(Repository repository, string? explicitName, Func<Branch, bool>? isOnRemote)
    {
        ArgumentNullException.ThrowIfNull(repository);

        if (!string.IsNullOrEmpty(explicitName) && ResolveExplicit(repository, explicitName) is { } named)
        {
            return named;
        }

        return ResolveRemoteDefault(repository, "origin", isOnRemote) ?? ResolveLocalDefault(repository);
    }

    /// <summary>
    /// True when <paramref name="branch"/> is the base itself or the local branch that shares the
    /// base's short name (local <c>main</c> for base <c>origin/main</c>); such
    /// branches are never reported as merged work or pruned.
    /// </summary>
    public static bool IsBaseOrCounterpart(Branch branch, Branch? baseBranch)
    {
        ArgumentNullException.ThrowIfNull(branch);
        if (baseBranch == null)
        {
            return false;
        }

        if (string.Equals(branch.CanonicalName, baseBranch.CanonicalName, StringComparison.Ordinal))
        {
            return true;
        }

        return new BaseBranchMatcher(baseBranch).Matches(branch);
    }

    internal readonly struct BaseBranchMatcher
    {
        readonly string? _canonicalName;
        readonly string? _remoteShortName;

        internal BaseBranchMatcher(Branch? baseBranch)
        {
            _canonicalName = baseBranch?.CanonicalName;
            _remoteShortName = baseBranch is { IsRemote: true } ? ShortNameOfRemoteBranch(baseBranch) : null;
        }

        internal bool Matches(Branch branch) =>
            string.Equals(branch.CanonicalName, _canonicalName, StringComparison.Ordinal)
            || string.Equals(branch.FriendlyName, _remoteShortName, StringComparison.Ordinal);
    }

    internal static Branch? ResolveExplicit(Repository repository, string name)
    {
        return repository.Branches[name]
            ?? repository.Branches[$"origin/{name}"]
            ?? repository.Branches.FirstOrDefault(branch =>
                branch.IsRemote && branch.FriendlyName.EndsWith($"/{name}", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The default branch of <paramref name="remoteName"/> as the remote-tracking refs have it:
    /// the target of its <c>HEAD</c>, then its main, master or develop. Local branches are never
    /// consulted, and a branch <paramref name="isOnRemote"/> says is gone is passed over. Returns
    /// null when none of those exist.
    /// </summary>
    internal static Branch? ResolveRemoteDefault(Repository repository, string remoteName,
        Func<Branch, bool>? isOnRemote = null)
    {
        if (repository.Refs[$"refs/remotes/{remoteName}/HEAD"] is SymbolicReference { Target: { } target }
            && repository.Branches[target.CanonicalName] is { Tip: not null } headTarget
            && isOnRemote?.Invoke(headTarget) != false)
        {
            return headTarget;
        }

        foreach (var name in DefaultNames)
        {
            if (repository.Branches[$"refs/remotes/{remoteName}/{name}"] is { Tip: not null } candidate
                && isOnRemote?.Invoke(candidate) != false)
            {
                return candidate;
            }
        }

        return null;
    }

    static Branch? ResolveLocalDefault(Repository repository)
    {
        foreach (var name in DefaultNames)
        {
            if (repository.Branches[name] is { IsRemote: false } candidate)
            {
                return candidate;
            }
        }

        return repository.Head.Reference is SymbolicReference ? repository.Head : null;
    }

    static string ShortNameOfRemoteBranch(Branch remoteBranch)
    {
        var prefix = remoteBranch.RemoteName + "/";
        return remoteBranch.FriendlyName.StartsWith(prefix, StringComparison.Ordinal)
            ? remoteBranch.FriendlyName[prefix.Length..]
            : remoteBranch.FriendlyName;
    }
}

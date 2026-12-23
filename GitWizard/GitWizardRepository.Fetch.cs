using System.Text.Json.Serialization;
using LibGit2Sharp;

namespace GitWizard;

public partial class GitWizardRepository
{
    // Kept on the object until a later fetch succeeds: a plain refresh, such as the one Live watch
    // runs after the fetch touches .git, does not make the comparison any fresher.
    string? _fetchFailure;

    // Tracking refs the last successful fetch found deleted on the remote, kept like the failure
    // above. A ref that has since moved to another commit was written again and counts again.
    IReadOnlyDictionary<string, string>? _deletedOnRemote;

    // The run's fetches while a fetching refresh is in progress, handed to submodules and worktrees.
    FetchSession? _fetchSession;

    /// <summary>
    /// True when the refresh itself failed. False for a clean refresh and for one whose only
    /// error is a failed fetch, where the local state was still read. Read from
    /// <see cref="RefreshError"/> alone, so it also holds for an entry loaded from a saved report.
    /// </summary>
    [JsonIgnore] public bool HasStatusError => RefreshError != null && !FetchSession.IsOnlyFetchFailure(RefreshError);

    // Fetches when this refresh has a session, and dates the entry. A failed fetch keeps the
    // previous LastFetchTime, since the comparison is no newer than it was.
    void FetchAndDateRemotes(string workingDirectory)
    {
        string commonGitDirectory;
        using (var repository = new Repository(workingDirectory))
        {
            commonGitDirectory = GitDirectoryFetchRecord.CommonGitDirectory(repository.Info.Path);
        }

        if (_fetchSession != null)
        {
            var outcome = _fetchSession.Fetch(workingDirectory, commonGitDirectory);
            _fetchFailure = outcome.Failure;
            if (_fetchFailure == null)
            {
                _deletedOnRemote = outcome.DeletedOnRemote;
                LastFetchTime = RefreshClock.GetLocalNow();
            }

            return;
        }

        if (_fetchFailure == null &&
            GitDirectoryFetchRecord.LastFetchUtc(commonGitDirectory) is { } recorded &&
            (LastFetchTime is null || recorded > LastFetchTime))
        {
            LastFetchTime = TimeZoneInfo.ConvertTime(recorded, RefreshClock.LocalTimeZone);
        }
    }

    // Whether a remote-tracking branch still says something about its remote: false once a fetch
    // found the branch gone there, also for the remote's HEAD when it points at such a ref.
    bool IsStillOnRemote(Branch branch)
    {
        if (branch.Tip is not { } tip)
        {
            return false;
        }

        if (_deletedOnRemote is not { Count: > 0 })
        {
            return true;
        }

        var canonicalName = branch.Reference.ResolveToDirectReference()?.CanonicalName ?? branch.CanonicalName;
        return !(_deletedOnRemote.TryGetValue(canonicalName, out var deletedAt) && deletedAt == tip.Sha);
    }

    List<Commit> RemoteTips(Repository repository) =>
        [.. repository.Branches.Where(branch => branch.IsRemote && IsStillOnRemote(branch)).Select(branch => branch.Tip)];

    void RecordFetchFailure()
    {
        if (_fetchFailure != null)
        {
            RefreshError = RefreshError is null
                ? _fetchFailure
                : _fetchFailure + FetchSession.ErrorSeparator + RefreshError;
        }
    }
}

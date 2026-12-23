using System.Text.Json.Serialization;
using LibGit2Sharp;

namespace GitWizard;

public partial class GitWizardRepository
{
    // Kept on the object until a later fetch succeeds: a plain refresh, such as the one Live watch
    // runs after the fetch touches .git, does not make the comparison any fresher.
    string? _fetchFailure;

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
            _fetchFailure = _fetchSession.Fetch(workingDirectory, commonGitDirectory);
            if (_fetchFailure == null)
            {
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

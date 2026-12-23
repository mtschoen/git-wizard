using System.Text.Json.Serialization;
using LibGit2Sharp;

namespace GitWizard;

public partial class GitWizardRepository
{
    // Unaltered is zero, so it needs no mask bit.
    const FileStatus UntrackedOrIgnored = FileStatus.NewInWorkdir | FileStatus.Ignored | FileStatus.Nonexistent;

    /// <summary>
    /// True when the pending changes include anything beyond untracked files. Set by the status step of
    /// the latest refresh; the parent's submodule <c>ignore=untracked</c> rule reads it.
    /// </summary>
    [JsonIgnore] internal bool HasTrackedPendingChanges { get; private set; }

    /// <summary>
    /// True when the latest refresh read the pending changes, whatever its other checks did. A parent
    /// counts a submodule's changes on this, so an unrelated failed check does not hide them.
    /// </summary>
    [JsonIgnore] internal bool PendingChangesChecked { get; private set; }

    bool _statusFallbackLogged;

    internal void RefreshPendingChangesStatus(Repository repository, bool deepRefresh,
        int trackedFileThreshold = RepositoryPendingChangesStatus.TrackedFileThreshold,
        Func<Repository, string[], GitCliResult>? runGit = null,
        TimeProvider? timeProvider = null, SplitRepositoryIndex? splitIndex = null)
    {
        var clock = timeProvider ?? (splitIndex == null ? TimeProvider.System : RefreshClock);
        try
        {
            try
            {
                if (repository.Info.IsBare)
                {
                    // A bare repository has no index or working tree to report status on.
                    return;
                }

                // Refresh the index to update stale stat data (slow on large repos / slow drives).
                // Only run during deep refresh to keep auto-refresh fast.
                if (deepRefresh)
                {
                    GitCli.RunIndexRefresh(repository);
                }

                if (splitIndex == null && SplitRepositoryIndex.IsUnsupported(repository))
                {
                    splitIndex = SplitRepositoryIndex.Read(repository);
                }

                if (splitIndex != null)
                {
                    if (!TryRefreshCliStatus(repository, runGit, clock, splitIndex))
                    {
                        throw new InvalidOperationException("Git could not retrieve status for the split index.");
                    }

                    return;
                }

                var routeBySize = repository.Index.Count >= trackedFileThreshold;
                var routeByTime = !routeBySize &&
                    (StatusTimeSeconds > RepositoryPendingChangesStatus.StatusTimeThresholdSeconds || UseCliStatus);
                if ((routeBySize || routeByTime) && TryRefreshCliStatus(repository, runGit, clock))
                {
                    UseCliStatus |= routeByTime;
                    return;
                }

                var startTimestamp = clock.GetTimestamp();
                var status = repository.RetrieveStatus(new StatusOptions { ExcludeSubmodules = true });
                HasPendingChanges = status.IsDirty;
                HasTrackedPendingChanges = status.Any(entry => (entry.State & ~UntrackedOrIgnored) != 0);
                NumberOfPendingChanges = 0;
                if (HasPendingChanges)
                {
                    // Type changes and conflicts are dirty but have no counted group.
                    NumberOfPendingChanges = status.Modified.Count() + status.Missing.Count() +
                        status.Staged.Count() + status.Removed.Count() + status.Added.Count() +
                        status.Untracked.Count() + status.RenamedInIndex.Count() + status.RenamedInWorkDir.Count();
                }

                AddStagedSubmoduleChangesToPendingChanges(repository,
                    path => status[$"{path}/"].State == FileStatus.NewInWorkdir,
                    path => (status[path].State & StagedSubmoduleChanges) != 0);
                StatusTimeSeconds = MeasureSeconds(clock, startTimestamp);
                UseCliStatus = false;
                PendingChangesChecked = true;
            }
            finally
            {
                IndexRefreshReason = new RepositoryIndexRefreshService(clock).Detect(repository, StatusTimeSeconds,
                    splitIndex != null);
            }
        }
        catch (Exception exception)
        {
            LogRepositoryException(exception, $"Exception retrieving status for {WorkingDirectory}");
        }
    }

    bool TryRefreshCliStatus(Repository repository, Func<Repository, string[], GitCliResult>? runGit,
        TimeProvider clock, SplitRepositoryIndex? splitIndex = null)
    {
        var startTimestamp = clock.GetTimestamp();
        var result = (runGit ?? GitCli.RunStatus)(repository,
        [
            "--no-optional-locks", "status", "--porcelain=v2", "-z", "--untracked-files=all",
            "--ignore-submodules=all"
        ]);
        if (result.Succeeded)
        {
            try
            {
                var status = RepositoryPendingChangesStatus.Parse(result.Output, repository.Info.WorkingDirectory);
                HasPendingChanges = status.IsDirty;
                HasTrackedPendingChanges = status.HasTrackedChanges;
                NumberOfPendingChanges = status.Count;
                AddStagedSubmoduleChangesToPendingChanges(repository,
                    path => status.UntrackedPaths.Contains($"{path}/"), _ => false, splitIndex);
                StatusTimeSeconds = MeasureSeconds(clock, startTimestamp);
                PendingChangesChecked = true;
                return true;
            }
            catch (FormatException)
            {
                // Invalid output is not a clean status; retain the libgit2 fallback.
            }
        }

        if (splitIndex == null && !_statusFallbackLogged)
        {
            _statusFallbackLogged = true;
            GitWizardLog.Log($"Git CLI status unavailable for {WorkingDirectory}; falling back to libgit2",
                GitWizardLog.LogType.Warning);
        }

        return false;
    }

    static double MeasureSeconds(TimeProvider clock, long startTimestamp) =>
        Math.Round(clock.GetElapsedTime(startTimestamp).TotalSeconds, 3);
}

using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using GitWizard.Discovery;
using LibGit2Sharp;

namespace GitWizard;

[Serializable]
public partial class GitWizardRepository
{
    /// <summary>
    /// RefreshError text set when a cached path exists but no longer resolves to a valid git
    /// repository. Shared with <see cref="GitWizardReport"/> so it can distinguish this "stale
    /// cache entry" case (safe to prune) from a merely missing directory (transient, kept).
    /// </summary>
    internal const string NotAGitRepositoryError = "Not a git repository";

    const int AuthorEmailCommitLimit = 200;
    const int RecentCommitLimit = 10;

    [JsonInclude] public string? WorkingDirectory { get; private set; }
    [JsonInclude] public string? CurrentBranch { get; internal set; }
    [JsonInclude] public bool IsDetachedHead { get; internal set; }
    [JsonInclude] public bool HasPendingChanges { get; internal set; }
    [JsonInclude] public int NumberOfPendingChanges { get; private set; }
    [JsonInclude] public bool IsWorktree { get; internal set; }
    [JsonInclude]
    [JsonConverter(typeof(OrdinalSortedDictionaryConverter<GitWizardRepository>))]
    public SortedDictionary<string, GitWizardRepository?>? Worktrees { get; private set; }

    [JsonIgnore] public bool IsRefreshing { get; private set; }
    [JsonInclude] public bool LocalOnlyCommits { get; internal set; }
    [JsonInclude] public int LocalCommitCount { get; private set; }
    // Older reports can contain raw URLs. Apply the same display redaction as a fresh refresh.
    [JsonInclude]
    [AllowNull]
    public List<string> RemoteUrls
    {
        get;
        private set => field = value is null ? [] : [.. value.Where(url => !string.IsNullOrEmpty(url))
            .Select(RemoteUrlDisplay.WithoutUserInfo)];
    } = [];
    // SSH rename comparisons need the account and original path spelling even when the display URLs coincide.
    [JsonIgnore]
    [field: NonSerialized]
    public IReadOnlyList<(string DisplayUrl, (string Account, string Path)? SshTarget)> RenameRemotes { get; private set; } = [];
    [JsonInclude] public DateTimeOffset? LastCommitDate { get; internal set; }
    public double RefreshTimeSeconds { get; set; }
    public double StatusTimeSeconds { get; set; }
    public bool UseCliStatus { get; set; }
    [JsonInclude]
    public RepositoryIndexRefreshReason? IndexRefreshReason { get; internal set; }

    /// <summary>Error message from the most recent failed refresh; cleared back to null once a
    /// later refresh begins succeeding, so this never reports a stale failure past a successful
    /// refresh.</summary>
    public string? RefreshError { get; set; }
    [JsonInclude]
    public HashSet<string>? AuthorEmails
    {
        get;
        internal set => field = value is not null && !value.Comparer.Equals(StringComparer.OrdinalIgnoreCase)
            ? new HashSet<string>(value, StringComparer.OrdinalIgnoreCase)
            : value;
    }
    [JsonInclude] public List<GitWizardCommitInfo>? RecentCommits { get; private set; }
    [JsonInclude] public int? DaysSinceLastCommit { get; internal set; }
    [JsonInclude] public string? MatchingBranchName { get; private set; }
    [JsonInclude] public string? DefaultBranch { get; private set; }
    public List<BranchInfo>? Branches { get; set; }

    /// <summary>Number of stashes. Always 0 on a linked worktree, whose stashes belong to the main checkout's row.</summary>
    public int StashCount { get; set; }

    /// <summary>Stashes whose every change is already on the base branch (content tier), so safe to drop.</summary>
    public int MergedStashCount { get; set; }

    /// <summary>
    /// Local branches with commits on no remote-tracking ref that are not merged into the base.
    /// 0 when the refresh skipped local-commit counting.
    /// </summary>
    public int LocalOnlyBranchCount { get; set; }

    /// <summary>Tip author date of the oldest branch counted in <see cref="LocalOnlyBranchCount"/>; null when there is none.</summary>
    public DateTimeOffset? OldestLocalOnlyBranchDate { get; set; }

    /// <summary>
    /// Tips of local branches that have commits on no remote-tracking ref, collected by
    /// <see cref="RefreshLocalOnlyCommits"/> for the branch phase. Null when that phase was
    /// skipped. A field, so it is never serialized.
    /// </summary>
    IReadOnlySet<string>? _localOnlyTipShas;

    /// <summary>Commits on the current branch's upstream not reachable from the current branch - i.e. how far behind the remote this checkout is. 0 when there is no upstream. See <see cref="BranchInfo.BehindDefault"/> for the unrelated local-default comparison.</summary>
    [JsonInclude] public int BehindRemoteCount { get; internal set; }

    /// <summary>Commits on the current branch not reachable from its upstream - i.e. unpushed commits on the checked-out branch. 0 when there is no upstream.</summary>
    [JsonInclude] public int AheadOfRemoteCount { get; private set; }

    /// <summary>When remote-tracking refs were last fetched: by a <c>fetchRemotes</c> refresh, or as git's own fetch record says; null when neither knows of a successful fetch. Shown beside <see cref="BehindRemoteCount"/> so a stale comparison is visible.</summary>
    [JsonInclude] public DateTimeOffset? LastFetchTime { get; internal set; }

    /// <summary>
    /// Test-only seam invoked at each phase boundary inside <see cref="Refresh"/> with the
    /// zero-based index of the phase about to run, in execution order. The cancellation and
    /// interleaving tests reuse this hook, so it stays minimal: one integer, no payload.
    /// </summary>
    internal Action<int>? PhaseObserverForTesting { get; set; }

    /// <summary>
    /// Test-only seam invoked on a thread that finds <see cref="_refreshGate"/> held by another
    /// thread, immediately before blocking in <see cref="Lock.Enter"/>. Never serialized.
    /// </summary>
    internal Action? RefreshGateContendedForTesting { get; set; }

    /// <summary>
    /// Serializes overlapping <see cref="Refresh"/> calls on THIS repository object so no two
    /// threads write its fields at once (docs/architecture.md "Refresh concurrency" - e.g. a
    /// Live-watch refresh racing a batch refresh on the same object). A field rather than a
    /// property, so <c>System.Text.Json</c> never sees it as part of the serialization surface.
    /// Deliberately a plain lock object rather than a <c>SemaphoreSlim</c>:
    /// <c>SemaphoreSlim</c> is <see cref="IDisposable"/>, and <see
    /// cref="GitWizardRepository"/> is constructed at every discovery and refresh call site
    /// without ever being disposed, so making the type disposable would turn every one of those
    /// call sites into an undisposed-object analyzer finding for no behavioral gain. A dedicated
    /// lock gives the same per-object mutual exclusion without that liability.
    /// </summary>
    readonly Lock _refreshGate = new();

    internal readonly ref struct RefreshGateScope(Lock gate)
    {
        public void Dispose() => gate.Exit();
    }

    internal RefreshGateScope EnterRefreshGate()
    {
        var onContended = RefreshGateContendedForTesting;
        if (onContended is null)
        {
            _refreshGate.Enter();
        }
        else if (!_refreshGate.TryEnter())
        {
            onContended();
            _refreshGate.Enter();
        }

        return new RefreshGateScope(_refreshGate);
    }

    /// <summary>
    /// Clock behind <see cref="RefreshTimeSeconds"/>. Internal so tests inject a deterministic
    /// clock instead of asserting on real elapsed time; never serialized.
    /// </summary>
    internal TimeProvider RefreshClock { get; set; } = TimeProvider.System;
    RepositoryRefreshOutcome _refreshOutcome;
    bool _skipWorktrees;

    [JsonConstructor]
    internal GitWizardRepository() { }

    public GitWizardRepository(string workingDirectory)
    {
        WorkingDirectory = workingDirectory;
    }

    public void Refresh(IUpdateHandler? updateHandler = null, bool fetchRemotes = false,
        bool deepRefresh = false, bool allBranches = false, bool computeLocalCommitCount = true,
        CancellationToken cancellationToken = default) =>
        _ = RefreshWithOutcome(updateHandler, fetchRemotes, deepRefresh, allBranches, computeLocalCommitCount,
            new GitWizardRepositoryRefreshContext(null, cancellationToken));

    internal RepositoryRefreshOutcome RefreshWithOutcome(IUpdateHandler? updateHandler = null,
        bool fetchRemotes = false, bool deepRefresh = false, bool allBranches = false,
        bool computeLocalCommitCount = true, GitWizardRepositoryRefreshContext sizeContext = default)
    {
        // Serialize overlapping Refresh calls on this object: RefreshSubmodules and
        // RefreshWorktrees recurse into Refresh on DIFFERENT GitWizardRepository objects (their
        // own submodule/worktree instances, each with their own _refreshGate), so taking this
        // lock here cannot self-deadlock.
        using var diagnosticScope = UnresolvedUpstreamDiagnosticScope.Open();
        using (EnterRefreshGate())
        {
            // The owning thread is the only writer of RefreshTimeSeconds: callers read it back
            // instead of timing the call themselves (docs/architecture.md "Refresh concurrency").
            var startTimestamp = RefreshClock.GetTimestamp();
            try
            {
                RefreshLocked(updateHandler, fetchRemotes, deepRefresh, allBranches, computeLocalCommitCount, sizeContext);
            }
            finally
            {
                RefreshTimeSeconds = Math.Round(RefreshClock.GetElapsedTime(startTimestamp).TotalSeconds, 1);
            }

            return _refreshOutcome;
        }
    }

    void RefreshLocked(IUpdateHandler? updateHandler, bool fetchRemotes, bool deepRefresh,
        bool allBranches, bool computeLocalCommitCount, GitWizardRepositoryRefreshContext sizeContext)
    {
        var cancellationToken = sizeContext.CancellationToken;
        _refreshOutcome = RepositoryRefreshOutcome.Success;
        PendingChangesChecked = false;
        if (string.IsNullOrEmpty(WorkingDirectory) || !Directory.Exists(WorkingDirectory))
        {
            _refreshOutcome = RepositoryRefreshOutcome.TransientFailure;
            // Expected for short-lived repositories (CI/test scratch repos under temp, deleted
            // between discovery and refresh): not an error, and Live drops the entry quietly.
            GitWizardLog.Log($"Working directory {WorkingDirectory} is invalid.", GitWizardLog.LogType.Debug);
            return;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            GitWizardLog.Log($"Refreshing {WorkingDirectory}");

            // Probe with IsValid before constructing Repository: a cached path whose .git is gone makes
            // the Repository ctor throw RepositoryNotFoundException on every refresh (first-chance
            // exception spam in the log). Zero-byte .git files (such as cache markers) make IsValid throw
            // "the .git file is malformed", so short-circuit them here as non-repositories while letting
            // non-empty malformed .git files and other libgit2 errors reach the catch below.
            if (RepositoryCandidateProbe.IsEmptyGitFile(WorkingDirectory) || !Repository.IsValid(WorkingDirectory))
            {
                _refreshOutcome = RepositoryRefreshOutcome.NonRepository;
                GitWizardLog.Log($"Working directory {WorkingDirectory} is not a git repository; skipping refresh.", GitWizardLog.LogType.Warning);
                MarkRefreshFailed(NotAGitRepositoryError, updateHandler);
                return;
            }

            _fetchSession = fetchRemotes ? sizeContext.Fetch ?? new FetchSession(FetchPrompting.Interactive) : null;
            _skipWorktrees = sizeContext.SkipWorktrees;
            FetchAndDateRemotes(WorkingDirectory);

            using var repository = new Repository(WorkingDirectory);
            IsRefreshing = true;
            RefreshError = null;
            RunRefreshPhases(updateHandler, repository, deepRefresh, allBranches, computeLocalCommitCount, sizeContext);
            RecordFetchFailure();
            IsRefreshing = false;
            NotifyRefreshCompleted(updateHandler);
        }
        catch (OperationCanceledException)
        {
            _refreshOutcome = RepositoryRefreshOutcome.Cancelled;
            GitWizardLog.Log($"Refresh timed out for {WorkingDirectory}", GitWizardLog.LogType.Warning);
            MarkRefreshFailed("Timed out", updateHandler);
        }
        catch (Exception exception)
        {
            if (IsOwnershipBlocked(exception))
            {
                _refreshOutcome = RepositoryRefreshOutcome.OwnershipBlocked;
                GitWizardLog.Log($"{OwnershipBlockedError}: {WorkingDirectory}", GitWizardLog.LogType.Warning);
                MarkRefreshFailed(OwnershipBlockedError, updateHandler);
                return;
            }

            if (TryFormatUnsupportedFormatError(exception, out var unsupportedFormatError))
            {
                _refreshOutcome = RepositoryRefreshOutcome.TransientFailure;
                GitWizardLog.Log($"{unsupportedFormatError}: {WorkingDirectory}", GitWizardLog.LogType.Warning);
                MarkRefreshFailed(unsupportedFormatError, updateHandler);
                return;
            }

            _refreshOutcome = RepositoryRefreshOutcome.TransientFailure;
            RefreshError = exception.Message;
            GitWizardLog.LogException(exception, $"Exception thrown trying to refresh {WorkingDirectory}");
            IsRefreshing = false;
            NotifyRefreshCompleted(updateHandler);
        }
    }

    /// <summary>
    /// Runs the refresh phases against an already-opened repository handle, checking the refresh context's
    /// cancellation token and firing <see cref="PhaseObserverForTesting"/>
    /// before each one with its zero-based index in execution order. Split out of <see
    /// cref="RefreshLocked"/> purely to keep that method short.
    /// </summary>
    void RunRefreshPhases(IUpdateHandler? updateHandler, Repository repository,
        bool deepRefresh, bool allBranches, bool computeLocalCommitCount, GitWizardRepositoryRefreshContext sizeContext)
    {
        var cancellationToken = sizeContext.CancellationToken;
        var workingDirectory = WorkingDirectory ?? string.Empty;
        // Discovery can list linked worktrees as top-level paths.
        var (commonDirectory, isMain) = SharedGitDirectories.ResolveCommonDirectory(repository);
        IsWorktree = !isMain;
        var refreshWorktrees = !IsWorktree && !_skipWorktrees;
        var sharedBranches = sizeContext.SharedBranches ?? (refreshWorktrees ? new CommonRepositoryRefreshCache() : null);
        var shared = Directory.Exists(Path.Combine(commonDirectory, "worktrees"))
            ? sharedBranches?.GetSlot(commonDirectory)
            : null;
        var phaseIndex = 0;
        HashSet<string> refreshedSubmoduleKeys = [];
        SplitRepositoryIndex? splitIndex = null;
        Step(() => refreshedSubmoduleKeys = RefreshSubmodules(updateHandler, repository, workingDirectory, out splitIndex, sharedBranches, cancellationToken));
        Step(() => CheckSubmoduleHealth(repository, workingDirectory, splitIndex));

        Step(() => RefreshHeadInfo(repository));
        Step(() =>
        {
            RefreshPendingChangesStatus(repository, deepRefresh, splitIndex: splitIndex);
            AddModifiedSubmodulesToPendingChanges(repository, refreshedSubmoduleKeys);
        });
        Step(() => RefreshRemoteUrls(repository.Network.Remotes.Select(remote => remote.Url)));
        // libgit2 looks for the shallow boundary in the opened checkout's git directory.
        // For a linked checkout the boundary lives in the common directory.
        using var commonHistory = IsWorktree && File.Exists(Path.Combine(commonDirectory, "shallow"))
            ? new Repository(commonDirectory)
            : null;
        _localOnlyTipShas = null;
        if (computeLocalCommitCount)
        {
            BeginStep();
            RefreshLocalOnlyCommits(repository, commonHistory, shared, cancellationToken);
        }
        else
        {
            LocalCommitCount = 0;
            LocalOnlyCommits = false;
        }

        BeginStep();
        RefreshBranchDivergence(repository, allBranches, commonHistory, shared, sizeContext.IsNestedWorktreeRefresh, cancellationToken);
        Step(() =>
        {
            RefreshRemoteDivergence(repository);
            RefreshPublishReadiness(repository);
        });
        Step(() => RefreshAuthorEmailsAndRecentCommits(repository));
        Step(() => RefreshSizeOnDisk(workingDirectory, sizeContext.SizeTally));
        if (refreshWorktrees)
        {
            Step(() => RefreshWorktrees(updateHandler, repository, allBranches, computeLocalCommitCount, sharedBranches, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
        }
        else
        {
            Worktrees = null;
        }

        return;

        void Step(Action action)
        {
            BeginStep();
            action();
        }

        void BeginStep()
        {
            PhaseObserverForTesting?.Invoke(phaseIndex++);
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    internal void RefreshRemoteUrls(IEnumerable<string> urls)
    {
        var remotes = urls.Where(url => !string.IsNullOrEmpty(url)).Select(RemoteUrlDisplay.Parse).ToList();
        RemoteUrls.Clear();
        RemoteUrls.AddRange(remotes.Select(remote => remote.DisplayUrl));
        RenameRemotes = [.. remotes.Where(remote => remote.DisplayUrl != RemoteUrlDisplay.InvalidRemoteUrl)];
    }

    // One revwalk feeds both the "My Repositories" author-email cache and the recent-commit
    // summary for report consumers. CommitSortStrategies.None skips libgit2's eager
    // time-sort preparation of the whole history; parents are still inserted by date.
    internal void RefreshAuthorEmailsAndRecentCommits(Repository repository)
    {
        var authorEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recentCommits = new List<GitWizardCommitInfo>(RecentCommitLimit);
        try
        {
            var headTip = repository.Head.Tip;
            if (headTip != null)
            {
                using var commonHistory = SharedGitDirectories.OpenCommonHistoryIfShallow(repository);
                var filter = new CommitFilter
                {
                    SortBy = CommitSortStrategies.None,
                    IncludeReachableFrom = headTip.Id
                };
                foreach (var commit in (commonHistory ?? repository).Commits.QueryBy(filter).Take(AuthorEmailCommitLimit))
                {
                    authorEmails.Add(commit.Author.Email);
                    if (recentCommits.Count < RecentCommitLimit)
                    {
                        recentCommits.Add(new GitWizardCommitInfo
                        {
                            Hash = commit.Sha[..7],
                            Message = commit.MessageShort,
                            Date = commit.Author.When,
                            AuthorEmail = commit.Author.Email
                        });
                    }
                }
            }

            AuthorEmails = authorEmails;
        }
        catch (Exception exception)
        {
            LogRepositoryException(exception,
                $"Exception collecting author emails and recent commits for {WorkingDirectory}");
        }

        // The recent commits keep whatever the walk produced before a failure, so a fault
        // late in the 200-commit walk still reports the ten newest commits.
        RecentCommits = recentCommits;
    }

    internal void NotifyRefreshCompleted(IUpdateHandler? updateHandler)
    {
        try
        {
            updateHandler?.OnRepositoryRefreshCompleted(this);
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, "Exception thrown by Refresh OnRepositoryRefreshCompleted callback.");
        }
    }

}

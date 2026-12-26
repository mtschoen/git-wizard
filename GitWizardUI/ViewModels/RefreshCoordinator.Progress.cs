using GitWizard.Discovery;

namespace GitWizardUI.ViewModels;

public sealed partial class RefreshCoordinator
{
    string? _progressDescription;

    // Plain int fields instead of int? so the UI drain (RefreshCoordinator.UiDrain.cs) can never
    // observe a torn read across the HasValue/Value pair of a two-field Nullable<int> struct
    // written from a worker thread while read from the UI thread. _progressActive replaces the
    // former HasValue sentinel; Volatile/Interlocked operations give StartProgress, UpdateProgress
    // and ApplyProgress explicit cross-thread visibility and monotonic ordering per session.
    volatile bool _progressActive;
    int _progressTotal;
    int _progressCount;

    // Set while the active progress is a discovery walk, whose length is unknown until it ends. The walking
    // threads replace the sample on every directory; the drain formats only the latest one.
    volatile bool _discoveryWalkActive;
    volatile DiscoveryProgress? _discoveryProgress;

    public void StartProgress(string description, int total) => BeginProgress(description, total, walksDirectories: false);

    public void StartDiscoveryWalk(string description, int rootCount) =>
        BeginProgress(description, rootCount, walksDirectories: true);

    public void ReportDiscoveryProgress(DiscoveryProgress progress)
    {
        if (!_discoveryWalkActive)
        {
            return;
        }

        _discoveryProgress = progress;
        ScheduleUIDrain();
    }

    void BeginProgress(string description, int total, bool walksDirectories)
    {
        _progressActive = false;
        _discoveryProgress = null;
        _discoveryWalkActive = walksDirectories;
        Interlocked.Exchange(ref _progressCount, 0);
        _progressDescription = description;
        Volatile.Write(ref _progressTotal, total);
        _progressActive = true;
        _ui.Post(() =>
        {
            if (!_discoveryWalkActive)
            {
                IsScanning = false;
            }

            ApplyProgress();
        });
    }

    // Ends progress that no later StartProgress replaced. The hide runs on the UI thread, after any drain already
    // applying the old progress there, and leaves progress that a newer refresh has started alone.
    void EndProgress()
    {
        _progressActive = false;
        _discoveryWalkActive = false;
        _ui.Post(() =>
        {
            if (!_progressActive)
            {
                IsProgressVisible = false;
                IsProgressIndeterminate = false;
            }
        });
    }

    public void UpdateProgress(int count)
    {
        while (true)
        {
            var current = Volatile.Read(ref _progressCount);
            if (count <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _progressCount, count, current) == current)
            {
                ScheduleUIDrain();
                return;
            }
        }
    }

    void ApplyProgress()
    {
        if (!_progressActive)
        {
            return;
        }

        var walking = _discoveryWalkActive;
        var total = Volatile.Read(ref _progressTotal);
        if (total <= 0)
        {
            IsProgressVisible = false;
            IsProgressIndeterminate = false;
            return;
        }

        var count = Volatile.Read(ref _progressCount);
        ProgressValue = (double)count / total;
        ProgressText = walking && _discoveryProgress is { } discoveryProgress
            ? discoveryProgress.Describe()
            : $"{_progressDescription} {count} / {total}";
        IsProgressIndeterminate = walking && count < total;
        // A finished walk keeps its line until the repository refresh takes it over, so the panel does not blink.
        IsProgressVisible = walking || count < total;
    }
}

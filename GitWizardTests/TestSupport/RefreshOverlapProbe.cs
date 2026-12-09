namespace GitWizardTests.TestSupport;

/// <summary>
/// Observes the nested refreshes of one outer refresh. A correct nested refresh runs inline on the
/// outer refresh's worker thread, one after another; a nested refresh scheduled onto other threads
/// is what multiplied concurrency (issue 453). The probe records thread identity instead of holding
/// a timed window open for an overlap, so no real time is involved.
/// </summary>
sealed class RefreshOverlapProbe
{
    readonly object _sync = new();
    readonly List<int> _entryThreadIds = [];
    int _active;

    public int MaximumActive { get; private set; }

    public IReadOnlyList<int> EntryThreadIds
    {
        get
        {
            lock (_sync)
            {
                return [.. _entryThreadIds];
            }
        }
    }

    public void OnPhase(int phaseIndex)
    {
        if (phaseIndex != 0)
        {
            return;
        }

        var active = Interlocked.Increment(ref _active);
        try
        {
            lock (_sync)
            {
                MaximumActive = Math.Max(MaximumActive, active);
                _entryThreadIds.Add(Environment.CurrentManagedThreadId);
            }
        }
        finally
        {
            _ = Interlocked.Decrement(ref _active);
        }

        throw new OperationCanceledException();
    }
}

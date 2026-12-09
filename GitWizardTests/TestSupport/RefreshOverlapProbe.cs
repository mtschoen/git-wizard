namespace GitWizardTests.TestSupport;

sealed class RefreshOverlapProbe : IDisposable
{
    readonly ManualResetEventSlim _secondEntered = new(false);
    readonly object _sync = new();
    int _entries;
    int _active;

    public int MaximumActive { get; private set; }

    public void OnPhase(int phaseIndex)
    {
        if (phaseIndex != 0)
        {
            return;
        }

        var active = Interlocked.Increment(ref _active);
        lock (_sync)
        {
            MaximumActive = Math.Max(MaximumActive, active);
        }

        var entry = Interlocked.Increment(ref _entries);
        try
        {
            if (entry == 1)
            {
                // Not a hang guard: this window is the overlap detector. The first refresh holds
                // phase 0 for the window so a buggy nested refresh can overlap and signal; a
                // correct gate never signals, so the window expires and the refresh proceeds.
                _ = _secondEntered.Wait(TestTimeouts.ShortHangGuard);
            }
            else
            {
                _secondEntered.Set();
            }
        }
        finally
        {
            _ = Interlocked.Decrement(ref _active);
        }

        throw new OperationCanceledException();
    }

    public void Dispose() => _secondEntered.Dispose();
}

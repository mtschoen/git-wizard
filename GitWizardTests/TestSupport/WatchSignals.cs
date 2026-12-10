using GitWizard.Watch;
using MFTLib.Index;

namespace GitWizardTests.TestSupport;

/// <summary>
/// Completes awaited conditions on the events a source and its indices already raise, so a watch test waits on the
/// production callback instead of polling. Registration and coalesced notifications schedule checks of current state
/// off the raising thread, so an early signal is not missed and no production lock is held while a condition reads
/// state, though overlapping events may coalesce into a single recheck rather than observing every intermediate state.
/// Waits observe the test's cancellation token; an unsatisfied condition without cancellation is bounded by the test
/// host's hang timeout.
/// </summary>
sealed class WatchSignals : IDisposable
{
    readonly Lock _gate = new();
    readonly List<(Func<bool> Condition, TaskCompletionSource Signal)> _waiters = [];
    readonly List<Action> _unsubscribers = [];
    bool _evaluating;
    bool _evaluateAgain;

    public WatchSignals(IndexVolumeChangeSource? source, IEnumerable<FileIndex> indices)
    {
        if (source is not null)
        {
            Action<VolumeReadinessSnapshot> readiness = _ => Notify();
            var capacity = Notify;
            Action<JournalWarning> journal = _ => Notify();
            Action<string, string> failed = (_, _) => Notify();
            Action<string> died = _ => Notify();
            source.ReadinessChanged += readiness;
            source.CapacityWarningsChanged += capacity;
            source.JournalWarningDetected += journal;
            source.DriveFailed += failed;
            source.SourceDied += died;
            _unsubscribers.Add(() =>
            {
                source.ReadinessChanged -= readiness;
                source.CapacityWarningsChanged -= capacity;
                source.JournalWarningDetected -= journal;
                source.DriveFailed -= failed;
                source.SourceDied -= died;
            });
        }

        foreach (var index in indices)
        {
            Action<WatchStateChange> stateChanged = _ => Notify();
            Action<FileChange> changed = _ => Notify();
            Action<WatchFault> faulted = _ => Notify();
            index.WatchStateChanged += stateChanged;
            index.Changed += changed;
            index.WatchFaulted += faulted;
            _unsubscribers.Add(() =>
            {
                index.WatchStateChanged -= stateChanged;
                index.Changed -= changed;
                index.WatchFaulted -= faulted;
            });
        }
    }

    /// <summary>Re-evaluates every pending condition; a test fake calls this when it changes state a condition reads.</summary>
    public void Notify()
    {
        lock (_gate)
        {
            if (_evaluating)
            {
                _evaluateAgain = true;
                return;
            }

            _evaluating = true;
        }

        _ = Task.Run(EvaluateWaiters);
    }

    /// <summary>
    /// Completes once <paramref name="condition" /> holds, checked on registration and on coalesced later notifications.
    /// </summary>
    public Task WhenAsync(Func<bool> condition)
    {
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            _waiters.Add((condition, signal));
        }

        Notify();
        return signal.Task.WaitAsync(TestContext.CurrentContext.CancellationToken);
    }

    public void Dispose()
    {
        foreach (var unsubscribe in _unsubscribers)
        {
            unsubscribe();
        }

        _unsubscribers.Clear();
    }

    void EvaluateWaiters()
    {
        while (true)
        {
            (Func<bool> Condition, TaskCompletionSource Signal)[] pending;
            lock (_gate)
            {
                _evaluateAgain = false;
                pending = [.. _waiters];
                if (pending.Length == 0)
                {
                    _evaluating = false;
                    return;
                }
            }

            foreach (var waiter in pending)
            {
                Complete(waiter);
            }

            lock (_gate)
            {
                if (!_evaluateAgain)
                {
                    _evaluating = false;
                    return;
                }
            }
        }
    }

    void Complete((Func<bool> Condition, TaskCompletionSource Signal) waiter)
    {
        try
        {
            if (!waiter.Condition())
            {
                return;
            }

            Remove(waiter);
            waiter.Signal.TrySetResult();
        }
        catch (Exception exception)
        {
            Remove(waiter);
            waiter.Signal.TrySetException(exception);
        }
    }

    void Remove((Func<bool> Condition, TaskCompletionSource Signal) waiter)
    {
        lock (_gate)
        {
            _waiters.Remove(waiter);
        }
    }
}

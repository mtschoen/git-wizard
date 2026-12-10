using System.Collections;

namespace GitWizardTests.TestSupport;

/// <summary>
/// A thread-safe record of observations that a test can await by predicate: <see cref="WhenAsync"/> completes when an
/// already recorded or later recorded item matches, so the test waits on the production callback instead of polling.
/// </summary>
sealed class AwaitableLog<T> : IEnumerable<T>
{
    readonly Lock _gate = new();
    readonly List<T> _items = [];
    readonly List<(Func<T, bool> Predicate, TaskCompletionSource Signal)> _waiters = [];

    public void Add(T item)
    {
        List<TaskCompletionSource> satisfied = [];
        lock (_gate)
        {
            _items.Add(item);
            for (var index = _waiters.Count - 1; index >= 0; index--)
            {
                if (_waiters[index].Predicate(item))
                {
                    satisfied.Add(_waiters[index].Signal);
                    _waiters.RemoveAt(index);
                }
            }
        }

        foreach (var signal in satisfied)
        {
            signal.TrySetResult();
        }
    }

    public Task WhenAsync(Func<T, bool> predicate)
    {
        lock (_gate)
        {
            if (_items.Any(predicate))
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((predicate, signal));
            return signal.Task;
        }
    }

    public IEnumerator<T> GetEnumerator()
    {
        lock (_gate)
        {
            return _items.ToList().GetEnumerator();
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

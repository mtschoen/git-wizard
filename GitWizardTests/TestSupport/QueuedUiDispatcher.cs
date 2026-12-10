using System.Collections.Concurrent;
using GitWizardUI.ViewModels.Services;

namespace GitWizardTests.TestSupport;

sealed class QueuedUiDispatcher(bool isOnUiThread = true) : IUiDispatcher
{
    readonly ConcurrentQueue<Action> _posted = new();
    readonly Lock _signalGate = new();
    TaskCompletionSource _nextPost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool IsOnUiThread => isOnUiThread;
    public int QueuedCount => _posted.Count;

    public void Post(Action action, string callbackName = "")
    {
        TaskCompletionSource posted;
        lock (_signalGate)
        {
            _posted.Enqueue(action);
            posted = _nextPost;
            _nextPost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        posted.TrySetResult();
    }

    public Task InvokeAsync(Action action, string callbackName = "") { action(); return Task.CompletedTask; }
    public Task InvokeAsync(Func<Task> action, string callbackName = "") => action();
    public Action TakeNext() => _posted.TryDequeue(out var action)
        ? action : throw new InvalidOperationException("No UI callback is queued.");
    public void RunNext() => TakeNext()();
    public void Drain()
    {
        while (_posted.TryDequeue(out var action))
        {
            action();
        }
    }

    // Completes once at least count callbacks are queued, so a test awaits a post made off its thread instead of polling.
    public async Task WhenQueuedAsync(int count)
    {
        while (true)
        {
            Task nextPost;
            lock (_signalGate)
            {
                if (_posted.Count >= count)
                {
                    return;
                }

                nextPost = _nextPost.Task;
            }

            await nextPost.ConfigureAwait(false);
        }
    }

    // Drains queued callbacks serially until condition holds, awaiting each later post instead of polling.
    public async Task DrainUntilAsync(Func<bool> condition)
    {
        while (true)
        {
            Drain();
            if (condition())
            {
                return;
            }

            await WhenQueuedAsync(1).ConfigureAwait(false);
        }
    }
}

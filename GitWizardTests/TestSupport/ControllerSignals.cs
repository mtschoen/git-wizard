using GitWizardUI.ViewModels.Services;

namespace GitWizardTests.TestSupport;

/// <summary>
/// A <see cref="QueuedUiDispatcher"/> that also counts posted callbacks, so a test that drains the queue by hand can
/// await the next post instead of polling the queue.
/// </summary>
sealed class PostCountingUiDispatcher : IUiDispatcher
{
    readonly QueuedUiDispatcher _inner = new();
    readonly AwaitableLog<int> _posts = new();
    int _postCount;

    public bool IsOnUiThread => _inner.IsOnUiThread;

    public int PostCount => Volatile.Read(ref _postCount);

    public void Post(Action action, string callbackName = "")
    {
        _inner.Post(action, callbackName);
        _posts.Add(Interlocked.Increment(ref _postCount));
    }

    public Task InvokeAsync(Action action, string callbackName = "") => _inner.InvokeAsync(action, callbackName);

    public Task InvokeAsync(Func<Task> action, string callbackName = "") => _inner.InvokeAsync(action, callbackName);

    public void Drain() => _inner.Drain();

    /// <summary>Completes once more callbacks have been posted than <paramref name="observedPostCount"/>.</summary>
    public Task WhenPostedAfterAsync(int observedPostCount) => _posts.WhenAsync(count => count > observedPostCount);
}

/// <summary>
/// The clock behind <see cref="GitWizard.GitWizardRepository.RefreshClock"/> for a test that must know when a refresh has
/// finished: a refresh reads the clock once when it starts and once more to record <c>RefreshTimeSeconds</c>, so the
/// second read completes <see cref="Completed"/>. Time never advances.
/// </summary>
sealed class RefreshCompletionClock : TimeProvider
{
    readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int _timestampReads;

    public Task Completed => _completed.Task;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;

    public override long GetTimestamp()
    {
        if (Interlocked.Increment(ref _timestampReads) == 2)
        {
            _completed.TrySetResult();
        }

        return 0;
    }
}

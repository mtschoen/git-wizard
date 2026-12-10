namespace GitWizardTests.TestSupport;

static class CancellationWaits
{
    /// <summary>
    /// Parks until <paramref name="token"/> is cancelled, then throws <see cref="OperationCanceledException"/>.
    /// A test double that models an operation that never finishes on its own awaits this instead of a
    /// real-time delay, so no timer is involved.
    /// </summary>
    public static Task UntilCancelledAsync(CancellationToken token) =>
        new TaskCompletionSource().Task.WaitAsync(token);
}

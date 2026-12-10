namespace GitWizardTests.TestSupport;

/// <summary>
/// Timestamps for values a test only records: observation times, commit signatures and file ages
/// that no assertion compares with the current time. A test that needs "now" injects a
/// <see cref="TimeProvider"/> and advances a <c>FakeTimeProvider</c> (see docs/testing.md,
/// "Wall-clock ban").
/// </summary>
static class FixedTime
{
    public static readonly DateTime Utc = new(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);

    public static readonly DateTimeOffset Offset = new(Utc);
}

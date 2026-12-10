namespace GitWizardTests.TestSupport;

/// <summary>A <see cref="TimeProvider"/> constructed with timestamps in seconds whose successive <c>GetTimestamp</c> reads return the corresponding ticks.</summary>
sealed class RecordedTimestampClock(params double[] timestampsInSeconds) : TimeProvider
{
    int _index;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() =>
        TimeSpan.FromSeconds(timestampsInSeconds[_index++]).Ticks;
}

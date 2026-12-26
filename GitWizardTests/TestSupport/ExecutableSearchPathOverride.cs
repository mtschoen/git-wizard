namespace GitWizardTests.TestSupport;

/// <summary>
/// Replaces PATH until disposed, so on Linux and macOS a process started by bare name can only come from the
/// given directory. Fixtures using it are non-parallelizable.
/// </summary>
sealed class ExecutableSearchPathOverride : IDisposable
{
    readonly string? _previous = Environment.GetEnvironmentVariable("PATH");

    public ExecutableSearchPathOverride(string directory) => Environment.SetEnvironmentVariable("PATH", directory);

    public void Dispose() => Environment.SetEnvironmentVariable("PATH", _previous);
}

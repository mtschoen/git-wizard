using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

/// <summary>
/// Covers <see cref="GitWizardConfiguration"/>'s save error handling (a write to an unwritable
/// path is logged, not thrown).
/// </summary>
[NonParallelizable]
public class GitWizardConfigurationErrorPathTests
{
    [Test]
    public void Save_LogsAndSwallows_WhenPathIsADirectory()
    {
        using var directory = new TempDirectory("gw-cfg-dir-");
        using var errorLog = new ErrorLogCapture();

        new GitWizardConfiguration().Save(directory.Path);

        Assert.That(errorLog.Messages, Has.Some.Contains("Failed to save configuration"),
            "Save must report the swallowed write failure through the log.");
    }

    [Test]
    public async Task SaveAsync_LogsAndSwallows_WhenPathIsADirectory()
    {
        using var directory = new TempDirectory("gw-cfg-dir-");
        using var errorLog = new ErrorLogCapture();

        await new GitWizardConfiguration().SaveAsync(directory.Path);

        Assert.That(errorLog.Messages, Has.Some.Contains("Failed to save configuration"),
            "SaveAsync must report the swallowed write failure through the log.");
    }

    sealed class ErrorLogCapture : IDisposable
    {
        readonly Action<string?, GitWizardLog.LogType>? _previousTypedSink = GitWizardLog.TypedLogMethod;

        public ErrorLogCapture()
        {
            GitWizardLog.TypedLogMethod = (message, type) =>
            {
                if (type == GitWizardLog.LogType.Error)
                {
                    Messages.Add(message);
                }
            };
        }

        public List<string?> Messages { get; } = [];

        public void Dispose() => GitWizardLog.TypedLogMethod = _previousTypedSink;
    }
}

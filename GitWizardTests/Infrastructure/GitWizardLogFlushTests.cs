using System.Globalization;
using System.Text.RegularExpressions;
using GitWizard;

namespace GitWizardTests;

/// <summary>
/// The process-exit flush must write every queued record, including the last ones, to the log
/// file before the process ends (git-wizard#454 W7). NonParallelizable because the file sink is
/// global static state.
/// </summary>
[NonParallelizable]
// Log flush tests exercise draining queued file records at exit.
public class GitWizardLogFlushTests
{
    const int QueuedRecordCount = 800;

    Action<string?> _originalLogMethod = Console.WriteLine;
    bool _originalSilentMode;

    [SetUp]
    public void SetUp()
    {
        _originalLogMethod = GitWizardLog.LogMethod;
        _originalSilentMode = GitWizardLog.SilentMode;
        GitWizardLog.CloseCurrentLogFile();
        GitWizardLog.SilentMode = false;
        GitWizardLog.LogMethod = _ => { };
    }

    [TearDown]
    public void TearDown()
    {
        GitWizardLog.CloseCurrentLogFile();
        GitWizardLog.SilentMode = _originalSilentMode;
        GitWizardLog.LogMethod = _originalLogMethod;
    }

    static async Task CompleteFileWriterAsync()
    {
        var channel = GitWizardLog._logChannel;
        Assert.That(channel.Writer.TryComplete(), Is.True);
        await GitWizardLog._writerTask!;
        GitWizardLog._logChannel = System.Threading.Channels.Channel.CreateBounded<string>(1);
    }

    [Test]
    public async Task FlushForProcessExit_WritesEveryQueuedRecord()
    {
        var token = Guid.NewGuid().ToString("N");
        for (var index = 0; index < QueuedRecordCount; index++)
        {
            GitWizardLog.Log($"flush-{token}-{index}");
        }

        GitWizardLog.FlushForProcessExit();

        var files = Directory.GetFiles(LocalFiles.GetLogFolderPath(), "GitWizardLog_*.log");
        var contents = string.Join(Environment.NewLine,
            await Task.WhenAll(files.Select(path => File.ReadAllTextAsync(path))));
        var written = Regex.Matches(contents, $@"flush-{token}-(\d+)")
            .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture));
        Assert.That(written, Is.EquivalentTo(Enumerable.Range(0, QueuedRecordCount)),
            "Every queued record must be written exactly once.");
    }

    [Test]
    public async Task FlushForProcessExit_WhenWriterFails_ReportsToStderrWithoutThrowing()
    {
        using var sandbox = new TestSupport.LocalFilesSandbox();
        var originalError = Console.Error;
        await using var stderr = new StringWriter();
        Console.SetError(stderr);
        try
        {
            await CompleteFileWriterAsync();
            GitWizardLog._writerTask = Task.FromException(new IOException("channel close failed"));

            Assert.DoesNotThrow(GitWizardLog.FlushForProcessExit);

            Assert.That(stderr.ToString(), Does.Contain("Failed to flush log at exit: channel close failed"));
        }
        finally
        {
            Console.SetError(originalError);
            GitWizardLog._logChannel = System.Threading.Channels.Channel.CreateBounded<string>(1);
            GitWizardLog._writerTask = null;
        }
    }

    [Test]
    public async Task Log_WhenErrorDiagnosticAlsoFails_RecoversForTheNextMessage()
    {
        using var sandbox = new TestSupport.LocalFilesSandbox();
        var originalError = Console.Error;
        Console.SetError(new ThrowingErrorWriter());
        try
        {
            await File.WriteAllTextAsync(LocalFiles.GetLogFolderPath(), "blocked");
            GitWizardLog.Log("discarded");
            await CompleteFileWriterAsync();
            GitWizardLog.CloseCurrentLogFile();

            File.Delete(LocalFiles.GetLogFolderPath());
            var recovered = $"recovered-{Guid.NewGuid():N}";
            GitWizardLog.Log(recovered);
            await CompleteFileWriterAsync();

            var files = Directory.GetFiles(LocalFiles.GetLogFolderPath(), "GitWizardLog_*.log");
            var contents = string.Join(Environment.NewLine,
                await Task.WhenAll(files.Select(path => File.ReadAllTextAsync(path))));
            Assert.That(contents, Does.Contain(recovered));
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [TestCase(1)]
    [TestCase(207)]
    public async Task Log_WhenChannelOverflows_ReportsEvictions_Issue1169(int evictedCount)
    {
        using var sandbox = new TestSupport.LocalFilesSandbox();
        var logFolder = LocalFiles.GetLogFolderPath();
        Directory.CreateDirectory(logFolder);
        var writerPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWriter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var originalEntryCreated = LocalFiles.LocalEntryCreated;
        var originalError = Console.Error;
        await using var stderr = new StringWriter();
        Console.SetError(stderr);
        LocalFiles.LocalEntryCreated = () =>
        {
            writerPaused.SetResult();
            releaseWriter.Task.GetAwaiter().GetResult();
        };
        try
        {
            GitWizardLog.Log("start file writer");
            await writerPaused.Task;
            for (var index = 0; index < 1000 + evictedCount; index++)
            {
                GitWizardLog.Log($"overflow record {index}.");
            }
            Assert.That(stderr.ToString(), Is.Empty, "Producers must not emit the warning.");
        }
        finally
        {
            releaseWriter.SetResult();
            GitWizardLog.CloseCurrentLogFile();
            LocalFiles.LocalEntryCreated = originalEntryCreated;
            Console.SetError(originalError);
        }

        var warning = $"[GitWizardLog] Log channel full, dropped {evictedCount} oldest record(s).";
        var contents = await File.ReadAllTextAsync(Directory.GetFiles(logFolder, "GitWizardLog_*.log").Single());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(contents, Does.Not.Contain($"overflow record {evictedCount - 1}."));
            Assert.That(contents, Does.Contain($"overflow record {evictedCount}."));
            Assert.That(contents, Does.Contain(warning));
            Assert.That(stderr.ToString(), Is.EqualTo(warning + Environment.NewLine));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Log_WhenChannelIsCompleted_WarnsOncePerHundredRejectedWrites_Issue1131(bool stderrThrows)
    {
        var warning = $"[GitWizardLog] Log channel closed, message dropped.{Environment.NewLine}";
        var originalChannel = GitWizardLog._logChannel;
        var originalError = Console.Error;
        using var stderr = new StringWriter();
        var completedChannel = System.Threading.Channels.Channel.CreateBounded<string>(1);
        completedChannel.Writer.Complete();
        GitWizardLog._logChannel = completedChannel;
        using var throwingError = new ThrowingErrorWriter(stderr);
        Console.SetError(stderrThrows ? throwingError : stderr);
        try
        {
            // Align to a warning without resetting the process-wide counter.
            for (var index = 0; index < 100 && stderr.GetStringBuilder().Length == 0; index++)
            {
                GitWizardLog.Log("rejected log record");
            }
            Assert.That(stderr.ToString(), Is.EqualTo(warning));
            stderr.GetStringBuilder().Clear();

            for (var index = 0; index < 99; index++)
            {
                GitWizardLog.Log("rejected log record");
            }
            Assert.That(stderr.ToString(), Is.Empty);

            GitWizardLog.Log("rejected log record");
            Assert.That(stderr.ToString(), Is.EqualTo(warning));
        }
        finally
        {
            Console.SetError(originalError);
            GitWizardLog._logChannel = originalChannel;
        }
    }

    sealed class ThrowingErrorWriter(TextWriter? output = null) : TextWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

        public override void WriteLine(string? value)
        {
            output?.WriteLine(value);
            throw new IOException("stderr unavailable");
        }
    }

    [Test]
    public async Task Log_AfterFlush_StillWritesToTheLogFile()
    {
        GitWizardLog.FlushForProcessExit();
        var marker = $"after-flush-{Guid.NewGuid():N}";

        GitWizardLog.Log(marker);
        GitWizardLog.CloseCurrentLogFile();

        var files = Directory.GetFiles(LocalFiles.GetLogFolderPath(), "GitWizardLog_*.log");
        var contents = string.Join(Environment.NewLine,
            await Task.WhenAll(files.Select(path => File.ReadAllTextAsync(path))));
        Assert.That(contents, Does.Contain(marker));
    }
}

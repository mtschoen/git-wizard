using GitWizard;

namespace GitWizardTests;

/// <summary>
/// The log writer must not capture the caller's synchronization context (git-wizard#605): a
/// context that is never pumped, such as a UI context at shutdown, would otherwise strand the
/// writer's continuations and block the draining close forever. NonParallelizable because the
/// file sink is global static state.
/// </summary>
[NonParallelizable]
// Log writer context tests exercise starting and draining the writer under an unpumped context.
public class GitWizardLogSynchronizationContextTests
{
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

    [Test]
    public async Task CloseCurrentLogFile_WithUnpumpedCallerContext_ReturnsAndPostsNothing()
    {
        var marker = $"unpumped-context-{Guid.NewGuid():N}";
        var context = new CountingSynchronizationContext();
        Exception? failure = null;

        // The helper thread plays the caller whose context is never pumped. The first close
        // restarts the writer under that context; the second drains the writer started there.
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                GitWizardLog.CloseCurrentLogFile();
                GitWizardLog.Log(marker);
                GitWizardLog.CloseCurrentLogFile();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(null);
            }
        })
        {
            IsBackground = true
        };
        thread.Start();

        // An unfinished join means CloseCurrentLogFile kept the writer on the caller's context;
        // the test host's blame hang collector bounds the wait (issue 841).
        thread.Join();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure, Is.Null);
            Assert.That(context.PostedCount, Is.Zero, "The writer must not post to the caller's context.");
        }

        var files = Directory.GetFiles(GitWizardApi.GetLogFolderPath(), "GitWizardLog_*.log");
        var contents = string.Join(Environment.NewLine,
            await Task.WhenAll(files.Select(path => File.ReadAllTextAsync(path))));
        Assert.That(contents, Does.Contain(marker));
    }

    /// <summary>A context that counts every posted callback and never runs it on its own.</summary>
    sealed class CountingSynchronizationContext : SynchronizationContext
    {
        int _postedCount;

        public int PostedCount => Volatile.Read(ref _postedCount);

        public override void Post(SendOrPostCallback d, object? state) =>
            Interlocked.Increment(ref _postedCount);
    }
}

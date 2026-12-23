using System.Threading.Channels;
using GitWizard;

namespace GitWizardTests.TestSupport;

// Log sink state isolation and file sink access shared by the logging fixtures.
public abstract class GitWizardLogFixture
{
    private protected Action<string?> _originalLogMethod = Console.WriteLine;
    private protected bool _originalSilentMode;
    private protected bool _originalVerboseMode;

    [SetUp]
    public void SetUp()
    {
        _originalLogMethod = GitWizardLog.LogMethod;
        _originalSilentMode = GitWizardLog.SilentMode;
        _originalVerboseMode = GitWizardLog.VerboseMode;
        GitWizardLog.CloseCurrentLogFile();
        GitWizardLog.VerboseMode = false;
        GitWizardLog.SilentMode = false;
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            GitWizardLog.CloseCurrentLogFile();
        }
        catch (ChannelClosedException)
        {
        }
        finally
        {
            GitWizardLog.VerboseMode = _originalVerboseMode;
            GitWizardLog.SilentMode = _originalSilentMode;
            GitWizardLog.LogMethod = _originalLogMethod;
        }
    }

    private protected static async Task CompleteFileWriterAsync()
    {
        var channel = GitWizardLog._logChannel;
        var writerTask = GitWizardLog._writerTask!;
        Assert.That(channel.Writer.TryComplete(), Is.True,
            "Test must own a live channel before completing it.");
        await writerTask;
        GitWizardLog._logChannel = Channel.CreateBounded<string>(1);
    }

    private protected static async Task<string> ReadLogFilesAsync()
    {
        var files = Directory.GetFiles(LocalFiles.GetLogFolderPath(), "GitWizardLog_*.log");
        Assert.That(files, Is.Not.Empty, "The real file sink created no log file.");
        var contents = await Task.WhenAll(files.Order(StringComparer.Ordinal)
            .Select(path => File.ReadAllTextAsync(path)));
        return string.Join(Environment.NewLine, contents);
    }
}

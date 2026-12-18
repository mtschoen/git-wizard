using GitWizard;
using GitWizard.CLI;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using MFTLibTestExtensions;

namespace GitWizardTests;

[TestFixture]
[NonParallelizable]
public class ProgramWatchHandoffTests
{
    LocalFilesSandbox? _sandbox;

    [SetUp]
    public void SetUp()
    {
        VolumeChangeSourceFactory._isElevatedOverride = () => true;
        _sandbox = new LocalFilesSandbox();
    }

    [TearDown]
    public void TearDown()
    {
        GitWizardLog.VerboseMode = false;
        GitWizardLog.SilentMode = true;
        _sandbox?.Dispose();
        VolumeChangeSourceFactory.ResetToDefaults();
    }

    [Test]
    public async Task RunWatchAsync_VerboseReadinessReplay_DoesNotRepeatUnchangedDriveLine_Issue1051()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("watched-repository");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var session = await files.OpenDirectorySessionAsync([files.TreePath], scripted);
        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            OpenIndexAsync = (_, _, _, _) => Task.FromResult(session),
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS roots must not be crawled"),
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = (path, _) => Directory.Exists(path),
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });
        var configuration = new GitWizardConfiguration
        {
            SearchPaths = { files.TreePath },
            IncludeTempDirectories = true
        };
        var runConfiguration = CliParser.Parse(["--watch", "-v"]);
        await using var stdout = new ReadySignalWriter();
        await using var stderr = new StringWriter();
        using var cancellation = new CancellationTokenSource();

        var watch = Program.RunWatchAsync(runConfiguration, configuration, coordinator, stdout, stderr, cancellation.Token);
        await stdout.Ready.WaitAsync(TestContext.CurrentContext.CancellationToken);
        await cancellation.CancelAsync();
        Assert.That(await watch, Is.Zero);

        var lines = stdout.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.That(lines.Count(line => line.Contains("drive: X state=caught-up", StringComparison.Ordinal)), Is.EqualTo(1), stdout.ToString());
    }

    sealed class ReadySignalWriter : StringWriter
    {
        readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Ready => _ready.Task;

        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value?.Contains("ready:", StringComparison.Ordinal) == true)
            {
                _ready.TrySetResult();
            }
        }
    }
}

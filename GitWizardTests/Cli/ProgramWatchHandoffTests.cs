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

    [Test]
    public async Task RunWatchAsync_BrokerSpawnFailure_PrintsMessageAndReturnsExitCodeOne()
    {
        using var temporaryRoot = new TempDirectory("watch-exit-");
        var repoPath = Path.Combine(temporaryRoot.Path, "repo");
        Directory.CreateDirectory(Path.Combine(repoPath, ".git"));
        var source = new DiagnosticVolumeChangeSource();
        source.Fail(new InvalidOperationException("The operation was canceled by the user."));
        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = false,
            IsLinux = true,
            CrawlRootAsync = (_, _, _) => Task.FromResult(new RecursiveDiscovery([repoPath], [], new Dictionary<string, string>())),
            OpenIndexAsync = (_, _, _, _) => throw new PlatformNotSupportedException(),
            ReadListAsync = LocalFiles.GetCachedRepositoryPathsAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = (path, _) => Directory.Exists(path),
            CreateLinuxSource = () => source
        });
        var configuration = new GitWizardConfiguration
        {
            SearchPaths = { temporaryRoot.Path },
            IncludeTempDirectories = true
        };
        var runConfiguration = CliParser.Parse(["--watch"]);
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();

        var exitCode = await Program.RunWatchAsync(runConfiguration, configuration, coordinator, stdout, stderr, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(stdout.ToString(), Does.Contain("Could not start the journal broker: The operation was canceled by the user."));
        }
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

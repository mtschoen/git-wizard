using GitWizard;
using GitWizard.CLI;
using GitWizardTests.TestSupport;
using LibGit2Sharp;
using MFTLibTestExtensions;

namespace GitWizardTests;

[TestFixture]
[NonParallelizable]
public class ProgramWatchStartupTests : ProgramWatchStartupFixture
{
    [Test]
    public async Task RunWatchCommandAsync_FreshDataFolder_RepairsEachEntryAtCreation_Issue624()
    {
        var freshHome = Path.Combine(_sandbox!.Path, "fresh-home");
        var repositoryPath = SearchPaths.NormalizePath(Directory.CreateDirectory(Path.Combine(_root, "watched-repository")).FullName);
        Directory.CreateDirectory(Path.Combine(repositoryPath, ".git"));
        var recorder = new CreationRepairRecorder();
        var source = new ScriptedVolumeChangeSource { KeepWatching = true };
        var coordinator = CreateLinuxCoordinator(
            () => source,
            async (_, _, cancellationToken) =>
            {
                await recorder.LogFileRepaired.WaitAsync(cancellationToken);
                return new RecursiveDiscovery([repositoryPath], [], new Dictionary<string, string>());
            });
        var originalLogMethod = GitWizardLog.LogMethod;
        GitWizardLog.CloseCurrentLogFile();
        Environment.SetEnvironmentVariable("GITWIZARD_HOME", freshHome);
        Environment.SetEnvironmentVariable(ElevatedDataFolderOwnership.InvokingUserVariable, "1000");
        GitWizardLog.LogMethod = _ => { };
        GitWizardLog.SilentMode = false;
        try
        {
            using var cancellation = new CancellationTokenSource();
            await using var stdout = new StringWriter();
            await using var stderr = new StringWriter();
            var configuration = new GitWizardConfiguration { SearchPaths = { _root }, IncludeTempDirectories = true };
            var watchTask = Program.RunWatchCommandAsync(CliParser.Parse(["--watch"]), configuration, coordinator,
                (stdout, stderr), () => Program.BeginDataFolderOwnership(recorder.Reassign, _ => new MemoryStream()), cancellation.Token);
            await source.WatchStarted;
            var whileWatching = recorder.Snapshot();
            var logFolderPath = LocalFiles.GetLogFolderPath();
            var logFilePath = Directory.GetFiles(logFolderPath, "GitWizardLog_*.log").Single();
            var listPath = LocalFiles.GetCachedRepositoryListPath();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(watchTask.IsCompleted, Is.False);
                Assert.That(whileWatching.Select(batch => batch.UserId), Is.EqualTo([1000u, 1000u, 1000u, 1000u, 1000u]));
                Assert.That(whileWatching.Select(batch => batch.NewlyRepaired),
                    Is.EqualTo((string[][])[[], [freshHome], [logFolderPath], [logFilePath], [listPath]]));
            }

            await cancellation.CancelAsync();
            var exitCode = await watchTask;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(exitCode, Is.Zero);
                Assert.That(LocalFiles.LocalEntryCreated, Is.Null);
                Assert.That(await File.ReadAllTextAsync(listPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(repositoryPath));
            }
        }
        finally
        {
            GitWizardLog.CloseCurrentLogFile();
            GitWizardLog.LogMethod = originalLogMethod;
            Environment.SetEnvironmentVariable("GITWIZARD_HOME", _sandbox.Path);
        }
    }

    [Test]
    public void BeginDataFolderOwnership_ReassignmentFailure_LogsError()
    {
        Environment.SetEnvironmentVariable(ElevatedDataFolderOwnership.InvokingUserVariable, "1000");
        var messages = new List<string>();
        var originalLogMethod = GitWizardLog.LogMethod;
        var originalTypedLogMethod = GitWizardLog.TypedLogMethod;
        GitWizardLog.LogMethod = message => messages.Add(message ?? string.Empty);
        GitWizardLog.TypedLogMethod = null;
        GitWizardLog.SilentMode = false;
        try
        {
            using var ownership = Program.BeginDataFolderOwnership((_, _) => 1, _ => new MemoryStream());

            Assert.That(messages, Has.All.Contains("Could not return 1 file(s)"));
            Assert.That(messages, Is.Not.Empty);
        }
        finally
        {
            GitWizardLog.LogMethod = originalLogMethod;
            GitWizardLog.TypedLogMethod = originalTypedLogMethod;
        }
    }

    [Test]
    public async Task LoadTrackedRepositoryPathsAsync_ColdPath_DiscoversRepositoryAndWritesList()
    {
        using var files = new PackedIndexFixture();
        var freshMarker = files.AddMarker("fresh");
        var fresh = SearchPaths.NormalizePath(Path.GetDirectoryName(freshMarker)!);
        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath }, IncludeTempDirectories = true };
        var coordinator = CreateCoordinator(files);

        var paths = await LoadTrackedRepositoryPathsAsync(config, coordinator);
        var cached = await LocalFiles.GetCachedRepositoryPathsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(paths, Does.Contain(fresh).IgnoreCase);
            Assert.That(cached, Does.Contain(fresh).IgnoreCase);
        }
    }

    [Test]
    public async Task LoadTrackedRepositoryPathsAsync_WarmReplay_DiscoversRepositoryCreatedAfterCacheWrite()
    {
        using var files = new PackedIndexFixture();
        var existingDir = Path.Combine(files.TreePath, "existing");
        Directory.CreateDirectory(Path.Combine(existingDir, ".git"));
        var existing = SearchPaths.NormalizePath(existingDir);
        await LocalFiles.SaveCachedRepositoryPathsAsync([existing]);

        var freshMarker = files.AddMarker("fresh");
        var fresh = SearchPaths.NormalizePath(Path.GetDirectoryName(freshMarker)!);

        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var session = await files.OpenDirectorySessionAsync([files.TreePath], scripted);

        var coordinator = CreateWindowsCoordinator((_, _, _, _) => Task.FromResult(session));

        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath }, IncludeTempDirectories = true };
        var paths = await LoadTrackedRepositoryPathsAsync(config, coordinator);
        var cached = await LocalFiles.GetCachedRepositoryPathsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(paths, Is.EquivalentTo([existing, fresh]).IgnoreCase);
            Assert.That(cached, Is.EquivalentTo([existing, fresh]).IgnoreCase);
        }
    }

    [Test]
    public async Task LoadTrackedRepositoryPathsAsync_LinuxMarksFirst_DiscoversTempRepo()
    {
        var repoPath = Path.Combine(_root, "linux-repo");
        Repository.Init(repoPath);
        var normalized = SearchPaths.NormalizePath(repoPath);

        var source = new DiagnosticVolumeChangeSource();
        var marksInstalled = false;

        var coordinator = CreateLinuxCoordinator(
            () =>
            {
                marksInstalled = true;
                return source;
            },
            (_, _, _) =>
            {
                Assert.That(marksInstalled, Is.True, "Marks must be installed before recursive crawling.");
                return Task.FromResult(new RecursiveDiscovery([normalized], [], new Dictionary<string, string>()));
            });

        var config = new GitWizardConfiguration { SearchPaths = { _root } };
        var paths = await LoadTrackedRepositoryPathsAsync(config, coordinator);
        var cached = await LocalFiles.GetCachedRepositoryPathsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(paths, Is.EquivalentTo([normalized]));
            Assert.That(cached, Is.EquivalentTo([normalized]));
        }
    }

    [Test]
    public async Task PrepareWatchAsync_Refusal_NoSecondSourceCreation()
    {
        using var files = new PackedIndexFixture();
        var openCount = 0;
        var coordinator = CreateWindowsCoordinator((_, _, _, _) =>
        {
            Interlocked.Increment(ref openCount);
            throw new InvalidOperationException("MFT access denied");
        });

        var request = new DiscoveryRequest(new GitWizardConfiguration { SearchPaths = { files.TreePath } }, DiscoveryPurpose.Watch, false, false, []);
        await using var startup = await coordinator.PrepareWatchAsync(request, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(openCount, Is.EqualTo(1));
            Assert.That(startup.Source, Is.Null);
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Unusable));
        }
    }

    [Test]
    public async Task PrepareWatchAsync_PartialHealthyDrive_ArmsHealthyDriveOnly()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("c-repo");
        var dRoot = Directory.CreateDirectory(Path.Combine(files.DirectoryPath, "d-repos")).FullName;

        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var session = await StatusSessions.OpenRequestedAsync(files, [files.TreePath, dRoot],
            [('C', SyntheticDriveBehavior.Ready), ('D', SyntheticDriveBehavior.ProducerFails)], scripted);

        var coordinator = CreateWindowsCoordinator((_, _, _, _) => Task.FromResult(session));

        var request = new DiscoveryRequest(new GitWizardConfiguration { SearchPaths = { files.TreePath, dRoot } }, DiscoveryPurpose.Watch, false, false, []);
        await using var startup = await coordinator.PrepareWatchAsync(request, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Partial));
            Assert.That(startup.Source, Is.Not.Null);
            Assert.That(startup.WatchVolumes, Is.EquivalentTo(["C"]));
        }
    }

    [Test]
    public async Task RunWatchAsync_EmptySuccess_DoesNotConsumeWatchEvents()
    {
        using var files = new PackedIndexFixture();
        var coordinator = CreateCoordinator(files);
        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath } };
        var runConfig = CliParser.Parse(["--watch"]);

        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        var exitCode = await Program.RunCommandCoreAsync(runConfig, config, coordinator, stdout, stderr, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Zero);
            Assert.That(stdout.ToString(), Does.Contain("No tracked repositories found; nothing to watch."));
        }
    }

    [Test]
    public void GetUnsupportedPlatformMessage_UnsupportedPlatform_ReturnsExactMessage()
    {
        var message = Program.GetUnsupportedPlatformMessage(isWindows: false, isLinux: false);

        Assert.That(message, Is.EqualTo("--watch requires Windows or Linux."));
    }

    [Test]
    public void GetUnsupportedPlatformMessage_WindowsPlatform_ReturnsNull()
    {
        var message = Program.GetUnsupportedPlatformMessage(isWindows: true, isLinux: false);

        Assert.That(message, Is.Null);
    }

    [Test]
    public void GetUnsupportedPlatformMessage_LinuxPlatform_ReturnsNull()
    {
        var message = Program.GetUnsupportedPlatformMessage(isWindows: false, isLinux: true);

        Assert.That(message, Is.Null);
    }

    [Test]
    public async Task RunWatchAsync_CachedRepositoryOutsideSearchRoots_StaysInDriveSetAndList()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("search-repo");
        var retainedRoot = Path.Combine(files.DirectoryPath, "elsewhere", "cached-repo");
        Directory.CreateDirectory(Path.Combine(retainedRoot, ".git"));
        var normalizedRetained = SearchPaths.NormalizePath(retainedRoot);
        await LocalFiles.SaveCachedRepositoryPathsAsync([normalizedRetained]);

        var treePath = files.TreePath;
        IReadOnlyList<string>? requestedDrives = null;
        var coordinator = CreateWindowsCoordinator((drives, _, _, _) =>
        {
            requestedDrives = drives;
            throw new InvalidOperationException("MFT access denied");
        });

        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath }, IncludeTempDirectories = true };
        var runConfig = CliParser.Parse(["--watch"]);

        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        var exitCode = await Program.RunWatchAsync(runConfig, config, coordinator, stdout, stderr, CancellationToken.None);
        var cached = await LocalFiles.GetCachedRepositoryPathsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(requestedDrives, Is.EquivalentTo([treePath, retainedRoot]).IgnoreCase,
                "The retained directory must join the configured search roots.");
            Assert.That(exitCode, Is.EqualTo(1), "An unusable discovery exits nonzero.");
            Assert.That(cached, Is.Not.Null, "An unusable discovery preserves the previous repository list.");
            Assert.That(cached, Does.Contain(normalizedRetained).IgnoreCase);
        }
    }

    [Test]
    public async Task LoadTrackedRepositoryPathsAsync_EmptyDiscoveryClearsStaleCache()
    {
        using var files = new PackedIndexFixture();
        var missing = SearchPaths.NormalizePath(Path.Combine(files.TreePath, "missing"));
        await LocalFiles.SaveCachedRepositoryPathsAsync([missing]);

        var coordinator = CreateCoordinator(files);
        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath } };
        var paths = await LoadTrackedRepositoryPathsAsync(config, coordinator);
        var cached = await LocalFiles.GetCachedRepositoryPathsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(paths, Is.Empty);
            Assert.That(cached, Is.Null);
        }
    }
}

using GitWizard;
using GitWizard.Watch;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;
using LibGit2Sharp;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests;

[TestFixture]
[Platform("Win")]
[Category("OsSpecific")]
[NonParallelizable]
public class MainViewModelLiveLiteralPathTests
{
    [Test]
    public async Task RefreshThenStartLive_CompleteInventoryWithExistingLiteralSibling_PreservesBothLines()
    {
        using var sandbox = new LocalFilesSandbox();
        using var files = new PackedIndexFixture();
        var cleanRoot = Path.Combine(files.TreePath, "clean");
        var ordinaryLeaf = Path.Combine(files.TreePath, "other", "leaf");
        var literalLeaf = ordinaryLeaf + " ";
        Task? liveTask = null;
        MainViewModel? vm = null;
        try
        {
            Directory.CreateDirectory(cleanRoot);
            CreateRepository(files.DirectoryPath, ordinaryLeaf, "ordinary leaf");
            files.AddMarker(Path.Combine("other", "leaf"));
            var configuration = new GitWizardConfiguration
            {
                SearchPaths = [cleanRoot],
                IncludeTempDirectories = true
            };
            await configuration.SaveAsync(GitWizardConfiguration.GetGlobalConfigurationPath());
            await LocalFiles.SaveCachedRepositoryPathsAsync([literalLeaf, ordinaryLeaf]);

            var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
            var sharedSource = SyntheticIndexSource.Create(files.Producer, scripted);
            var cleanIndex = await files.OpenMftIndexAsync(sharedSource, 'X', RootKey.FromDirectory(cleanRoot));
            var retainedIndex = await files.OpenMftIndexAsync(sharedSource, 'X', RootKey.FromDirectory(ordinaryLeaf));
            var session = PackedIndexFixture.Owner([cleanIndex, retainedIndex], cleanRoot, ordinaryLeaf);
            Directory.CreateDirectory(Literal(literalLeaf));
            var coordinator = CreateCoordinator(session);

            var ct = TestContext.CurrentContext.CancellationToken;
            vm = TestViewModels.Create();
            vm.LiveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.Available, 0);
            vm.LiveWatch.IsElevated = () => false;
            var startupCompleted = new TaskCompletionSource<WatchStartupResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.LiveWatch.PrepareWatchAsync = async (request, prepared, progress, cancellationToken) =>
            {
                var result = await coordinator.PrepareWatchAsync(request, prepared, progress, cancellationToken);
                startupCompleted.TrySetResult(result);
                return result;
            };

            await vm.Refresh.RefreshAsync();
            liveTask = vm.LiveWatch.ToggleLiveAsync();
            if (await Task.WhenAny(startupCompleted.Task, liveTask) == liveTask)
            {
                await liveTask;
                Assert.Fail($"Live watch exited before arming: {vm.StatusHeader.HeaderText}");
            }

            var startup = await startupCompleted.Task.WaitAsync(ct);
            var lines = await File.ReadAllLinesAsync(LocalFiles.GetCachedRepositoryListPath(), ct);
            var displayedPaths = vm.RepositoryList.AllRepositories.Select(node => node.WorkingDirectory).ToArray();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.CompleteNonempty),
                    $"Errors: {string.Join("; ", startup.Inventory.Errors.Select(kv => $"{kv.Key}={kv.Value}"))}");
                Assert.That(lines, Is.EquivalentTo([literalLeaf, ordinaryLeaf]).IgnoreCase);
                Assert.That(lines, Has.Length.EqualTo(2));
                Assert.That(displayedPaths, Does.Contain(ordinaryLeaf).IgnoreCase);
                Assert.That(displayedPaths, Does.Not.Contain(literalLeaf).IgnoreCase);
            }
        }
        finally
        {
            if (vm is not null)
            {
                await vm.DisposeAsync();
            }

            if (liveTask is not null)
            {
                await liveTask;
            }

            TempDirectoryCleanup.DeleteOrReport(Literal(literalLeaf));
        }
    }

    static RepositoryDiscoveryCoordinator CreateCoordinator(MftIndexSession session)
    {
        var defaults = RepositoryDiscoveryDependencies.CreateDefault();
        return new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("Windows Live must not crawl recursively."),
            OpenIndexAsync = (_, _, _, _) => Task.FromResult(session),
            ReadListAsync = defaults.ReadListAsync,
            WriteListAsync = LocalFiles.SaveCachedRepositoryPathsAsync,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });
    }

    static void CreateRepository(string stagingParent, string destination, string identity)
    {
        var staging = Path.Combine(stagingParent, "staging-" + Guid.NewGuid().ToString("N"));
        Repository.Init(staging);
        var signature = new Signature("Test", "test@example.com", FixedTime.Offset);
        using (var repository = new Repository(staging))
        {
            repository.Commit(identity, signature, signature, new CommitOptions { AllowEmptyCommit = true });
        }

        Directory.CreateDirectory(Literal(Path.GetDirectoryName(destination)!));
        Directory.Move(Literal(staging), Literal(destination));
    }

    static string Literal(string path) => @"\\?\" + path;
}

using GitWizard;
using GitWizardTests.TestSupport;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.Discovery;

// Journal changes buffered during catch-up and replayed into the startup inventory.
[TestFixture]
public class WindowsWatchStartupReplayTests : WindowsWatchStartupFixture
{
    [Test]
    public async Task StartupBuffering_Invalidation_CreateThenDeleteDoesNotResurrect()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource();
        var index = await files.OpenMftIndexAsync(scripted, 'X', RootKey.FromDirectory(files.TreePath));
        var connection = new CountingOwner();
        var session = new MftIndexSession([index], connection, [files.TreePath], new Dictionary<string, string>());

        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS roots must not be crawled."),
            OpenIndexAsync = (_, _, _, _) => Task.FromResult(session),
            ReadListAsync = _ => Task.FromResult<string[]?>([]),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (path, _) => !path.EndsWith("temp-repo", StringComparison.OrdinalIgnoreCase),
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath } };
        var request = new DiscoveryRequest(config, DiscoveryPurpose.Watch, false, false, []);
        using var cts = new CancellationTokenSource();

        var startupTask = coordinator.PrepareWatchAsync(request, null, cts.Token);
        await scripted.WaitForStartAsync('X', 1, CancellationToken.None);

        // While buffering, simulate Create followed by Delete for temp-repo
        await scripted.WatchFor('X').PublishBatchAsync([
            Entry(60, 5, "temp-repo", SyntheticJournalReason.FileCreate, isDirectory: true),
            Entry(61, 60, ".git", SyntheticJournalReason.FileCreate, isDirectory: true),
            Entry(61, 60, ".git", SyntheticJournalReason.FileDelete, isDirectory: true),
            Entry(60, 5, "temp-repo", SyntheticJournalReason.FileDelete, isDirectory: true)
        ], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1002), TestContext.CurrentContext.CancellationToken);
        await scripted.WatchFor('X').PublishCaughtUpAsync(TestContext.CurrentContext.CancellationToken);

        await using var startup = await startupTask;

        Assert.That(startup.Inventory.Paths.Any(p => p.EndsWith("temp-repo", StringComparison.OrdinalIgnoreCase)), Is.False, "Replay create-then-delete must not resurrect deleted repo.");
    }

    [Test]
    public async Task StartupBuffering_BufferedBatches_AttachedToStartupForTheService()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource();
        var index = await files.OpenMftIndexAsync(scripted, 'X', RootKey.FromDirectory(files.TreePath));
        var connection = new CountingOwner();
        var session = new MftIndexSession([index], connection, [files.TreePath], new Dictionary<string, string>());

        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS roots must not be crawled."),
            OpenIndexAsync = (_, _, _, _) => Task.FromResult(session),
            ReadListAsync = _ => Task.FromResult<string[]?>([]),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath } };
        var request = new DiscoveryRequest(config, DiscoveryPurpose.Watch, false, false, []);
        using var cts = new CancellationTokenSource();

        var startupTask = coordinator.PrepareWatchAsync(request, null, cts.Token);
        await scripted.WaitForStartAsync('X', 1, CancellationToken.None);

        // A modification under the already-tracked repository arrives during catch-up.
        await scripted.WatchFor('X').PublishBatchAsync([
            Entry(50, 6, "notes.txt", SyntheticJournalReason.FileCreate)
        ], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1002), TestContext.CurrentContext.CancellationToken);
        await scripted.WatchFor('X').PublishCaughtUpAsync(TestContext.CurrentContext.CancellationToken);

        await using var startup = await startupTask;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.StartupBatches, Is.Not.Empty,
                "Catch-up batches must survive membership reconciliation for the watch service.");
            Assert.That(startup.StartupBatches.SelectMany(batch => batch.Entries)
                .Any(entry => entry.FullPath.EndsWith("notes.txt", StringComparison.OrdinalIgnoreCase)), Is.True,
                "The buffered modification must reach the service, not vanish with the buffer.");
        }
    }

    [Test]
    public async Task StartupBuffering_ReplayCandidate_PolicyFiltersHiddenDirectory()
    {
        using var files = new PackedIndexFixture();
        var plainRepo = Path.Combine(files.TreePath, "newrepo");
        var hiddenRepo = Path.Combine(files.TreePath, ".hidden", "repo");
        var scripted = new ScriptedWatchSource();
        var index = await files.OpenMftIndexAsync(scripted, 'X', RootKey.FromDirectory(files.TreePath));
        var connection = new CountingOwner();
        var session = new MftIndexSession([index], connection, [files.TreePath], new Dictionary<string, string>());

        // Both repositories exist on disk only after the index block was packed: the plain
        // one must enter the inventory through replay, the hidden one must not.
        Directory.CreateDirectory(Path.Combine(plainRepo, ".git"));
        Directory.CreateDirectory(Path.Combine(hiddenRepo, ".git"));

        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS roots must not be crawled."),
            OpenIndexAsync = (_, _, _, _) => Task.FromResult(session),
            ReadListAsync = _ => Task.FromResult<string[]?>([]),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });

        var config = new GitWizardConfiguration { SearchPaths = { files.TreePath }, SkipHiddenDirectories = true };
        var request = new DiscoveryRequest(config, DiscoveryPurpose.Watch, false, false, []);
        using var cts = new CancellationTokenSource();

        var startupTask = coordinator.PrepareWatchAsync(request, null, cts.Token);
        await scripted.WaitForStartAsync('X', 1, CancellationToken.None);

        await scripted.WatchFor('X').PublishBatchAsync([
            Entry(50, 5, "newrepo", SyntheticJournalReason.FileCreate, isDirectory: true),
            Entry(51, 50, ".git", SyntheticJournalReason.FileCreate, isDirectory: true),
            Entry(60, 5, ".hidden", SyntheticJournalReason.FileCreate, isDirectory: true),
            Entry(61, 60, "repo", SyntheticJournalReason.FileCreate, isDirectory: true),
            Entry(62, 61, ".git", SyntheticJournalReason.FileCreate, isDirectory: true)
        ], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1002), TestContext.CurrentContext.CancellationToken);
        await scripted.WatchFor('X').PublishCaughtUpAsync(TestContext.CurrentContext.CancellationToken);

        await using var startup = await startupTask;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.Inventory.Paths, Does.Contain(plainRepo).IgnoreCase,
                "A filesystem-valid replay candidate under a search root joins the inventory.");
            Assert.That(startup.Inventory.Paths.Any(path =>
                    path.Contains(".hidden", StringComparison.OrdinalIgnoreCase)), Is.False,
                "A replay candidate under a hidden directory must respect SkipHiddenDirectories.");
        }
    }
}

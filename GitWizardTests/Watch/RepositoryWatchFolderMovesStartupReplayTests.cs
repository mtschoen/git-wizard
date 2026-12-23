using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using static GitWizardTests.TestSupport.WatchEventDrain;

namespace GitWizardTests.Watch;

// Folder moves and deletions replayed from the startup buffer.
[TestFixture]
public class RepositoryWatchFolderMovesStartupReplayTests
{
    [Test]
    public async Task StartupReplayDoesNotEmitDuplicateCreatedForAlreadyTrackedDestination()
    {
        using var temporary = new TempDirectory("watch-startup-replay-dedupe-");
        var oldParent = Path.Combine(temporary.Path, "old");
        var oldRepo = Path.Combine(oldParent, "repo");
        var newParent = Path.Combine(temporary.Path, "landed");
        var newRepo = Path.Combine(newParent, "repo");
        Directory.CreateDirectory(Path.Combine(newRepo, ".git"));

        var volume = WatchPath.Parse(oldParent).Volume!;
        List<VolumeChangeBatch> startupBatches =
        [
            new(volume, [new VolumeChangeEntry(Path.Combine(oldRepo, ".git"), VolumeEntryKind.Created)]),
            new(volume, [
                new VolumeChangeEntry(oldParent, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(newParent, VolumeEntryKind.MovedIn)
            ]) { IsPairedDirectoryRename = true }
        ];
        var configuration = new GitWizardConfiguration { IncludeTempDirectories = true };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Watch, false, false, [newRepo]);
        var scope = DiscoveryScope.CreateExpanded(request, [temporary.Path], [newRepo], []);
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.CompleteNonempty,
            Route = DiscoveryRoute.Indexed,
            Paths = [newRepo],
            RequestedNtfsDrives = [volume],
            Observations = [],
            RootStatuses = [],
            Errors = new Dictionary<string, string>(),
            WatchExcludedRoots = []
        };
        await using var startup = new WatchStartupResult(
            inventory, new VolumeArmResult(new Dictionary<string, string>(), []),
            new ScriptedVolumeChangeSource([]), [volume], scope, startupBatches);
        var service = new RepositoryWatchService(startup, debounce: TimeSpan.Zero)
        {
            DebounceClock = new FakeTimeProvider()
        };

        var events = await DrainAsync(service);

        Assert.That(events.Any(change => change.Kind == RepositoryChangeKind.Created && change.RepoRoot == newRepo), Is.False);
    }

    [Test]
    public async Task StartupReplayPreservesReconciledBareRepositoryAfterBufferedParentDelete()
    {
        using var temporary = new TempDirectory("watch-startup-replay-bare-");
        var parent = Path.Combine(temporary.Path, "parent");
        var bareRepo = Path.Combine(parent, "repo.git");
        Directory.CreateDirectory(Path.Combine(bareRepo, "objects"));
        Directory.CreateDirectory(Path.Combine(bareRepo, "refs"));
        await File.WriteAllTextAsync(Path.Combine(bareRepo, "HEAD"), "ref: refs/heads/main\n", TestContext.CurrentContext.CancellationToken);

        var volume = WatchPath.Parse(parent).Volume!;
        List<VolumeChangeBatch> startupBatches =
        [
            new(volume, [new VolumeChangeEntry(parent, VolumeEntryKind.Deleted)]),
            new(volume, [
                new VolumeChangeEntry(Path.Combine(bareRepo, "HEAD"), VolumeEntryKind.Created),
                new VolumeChangeEntry(Path.Combine(bareRepo, "objects"), VolumeEntryKind.Created),
                new VolumeChangeEntry(Path.Combine(bareRepo, "refs"), VolumeEntryKind.Created)
            ])
        ];
        List<VolumeChangeBatch> liveBatches =
        [
            new(volume, [new VolumeChangeEntry(Path.Combine(bareRepo, "HEAD"), VolumeEntryKind.Modified)])
        ];
        var configuration = new GitWizardConfiguration { IncludeTempDirectories = true };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Watch, false, false, [bareRepo]);
        var scope = DiscoveryScope.CreateExpanded(request, [temporary.Path], [bareRepo], []);
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.CompleteNonempty,
            Route = DiscoveryRoute.Indexed,
            Paths = [bareRepo],
            RequestedNtfsDrives = [volume],
            Observations = [],
            RootStatuses = [],
            Errors = new Dictionary<string, string>(),
            WatchExcludedRoots = []
        };
        await using var startup = new WatchStartupResult(
            inventory, new VolumeArmResult(new Dictionary<string, string>(), []),
            new ScriptedVolumeChangeSource(liveBatches), [volume], scope, startupBatches);
        var service = new RepositoryWatchService(startup, debounce: TimeSpan.Zero)
        {
            DebounceClock = new FakeTimeProvider()
        };

        var events = await DrainAsync(service);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(events.Any(change => change.Kind == RepositoryChangeKind.Deleted && change.RepoRoot == bareRepo), Is.False);
            Assert.That(events, Has.Some.EqualTo(new RepositoryChangeEvent(bareRepo, RepositoryChangeKind.Changed)));
        }
    }

    [Test]
    public async Task StartupReplayEvictsReplayAddedDescendantOnBufferedParentDelete()
    {
        using var temporary = new TempDirectory("watch-startup-replay-evict-");
        var survivor = Path.Combine(temporary.Path, "survivor");
        var removedParent = Path.Combine(temporary.Path, "gone");
        var transientRepo = Path.Combine(removedParent, "repo");
        Directory.CreateDirectory(Path.Combine(survivor, ".git"));

        var volume = WatchPath.Parse(survivor).Volume!;
        List<VolumeChangeBatch> startupBatches =
        [
            new(volume, [new VolumeChangeEntry(Path.Combine(transientRepo, ".git"), VolumeEntryKind.Created)]),
            new(volume, [new VolumeChangeEntry(removedParent, VolumeEntryKind.Deleted)])
        ];
        var configuration = new GitWizardConfiguration { IncludeTempDirectories = true };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Watch, false, false, [survivor]);
        var scope = DiscoveryScope.CreateExpanded(request, [temporary.Path], [survivor], []);
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.CompleteNonempty,
            Route = DiscoveryRoute.Indexed,
            Paths = [survivor],
            RequestedNtfsDrives = [volume],
            Observations = [],
            RootStatuses = [],
            Errors = new Dictionary<string, string>(),
            WatchExcludedRoots = []
        };
        await using var startup = new WatchStartupResult(
            inventory, new VolumeArmResult(new Dictionary<string, string>(), []),
            new ScriptedVolumeChangeSource([]), [volume], scope, startupBatches);
        var service = new RepositoryWatchService(startup, debounce: TimeSpan.Zero)
        {
            DebounceClock = new FakeTimeProvider()
        };

        var events = await DrainAsync(service);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(events, Has.Count.EqualTo(2));
            Assert.That(events[0], Is.EqualTo(new RepositoryChangeEvent(transientRepo, RepositoryChangeKind.Created)));
            Assert.That(events[1], Is.EqualTo(new RepositoryChangeEvent(transientRepo, RepositoryChangeKind.Deleted)));
        }
    }
}

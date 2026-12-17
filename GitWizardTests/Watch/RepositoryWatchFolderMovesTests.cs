using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using Microsoft.Extensions.Time.Testing;
using static GitWizardTests.TestSupport.WatchEventDrain;

namespace GitWizardTests.Watch;

[TestFixture]
public class RepositoryWatchFolderMovesTests
{
    [TestCase(@"X:\", @"X:\proj", @"X:\proj\one", @"X:\proj\deep\two", @"X:\projects\three", "X")]
    [TestCase("/", "/proj", "/proj/one", "/proj/deep/two", "/projects/three", "/")]
    public async Task OldPathOnlyDeletesDescendantsAndAllowsRecreation(
        string searchRoot, string oldPath, string first, string second, string neighbor, string volume)
    {
        var separator = volume == "/" ? "/" : "\\";
        var batch = new VolumeChangeBatch(volume, [
            new VolumeChangeEntry(oldPath, VolumeEntryKind.Deleted),
            new VolumeChangeEntry(first + separator + ".git", VolumeEntryKind.Created),
            new VolumeChangeEntry(second + separator + "file", VolumeEntryKind.Modified),
            new VolumeChangeEntry(neighbor + separator + "file", VolumeEntryKind.Modified)
        ]);
        var service = new RepositoryWatchService(new ScriptedVolumeChangeSource([batch]),
            trackedRoots: [first, second, neighbor], searchRoots: [searchRoot]);

        var events = await DrainAsync(service);

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(events.Take(2), Is.EquivalentTo([
            new RepositoryChangeEvent(first, RepositoryChangeKind.Deleted),
            new RepositoryChangeEvent(second, RepositoryChangeKind.Deleted)
        ]));
        Assert.That(events.Skip(2), Is.EqualTo([
            new RepositoryChangeEvent(first, RepositoryChangeKind.Created),
            new RepositoryChangeEvent(neighbor, RepositoryChangeKind.Changed)
        ]));
    }

    [Test]
    public void AncestorDeletionRespectsIgnoredAndExcludedTempDescendants()
    {
        using var temporary = new TempDirectory("watch-folder-exclusions-");
        var filesystemRoot = Path.GetPathRoot(temporary.Path)!;
        var ignored = Path.Combine(filesystemRoot, "ignored");
        var admitted = Path.Combine(filesystemRoot, "projects", "repo");
        var filter = new RepositoryChangeFilter(
            [admitted, Path.Combine(ignored, "repo"), Path.Combine(temporary.Path, "repo")],
            searchRoots: [filesystemRoot], ignoredPaths: [ignored]);

        var result = filter.Classify([new VolumeChangeEntry(filesystemRoot, VolumeEntryKind.Deleted)]);

        Assert.That(result.Deleted, Is.EqualTo([admitted]));
    }

    [TestCase(false, true)]
    [TestCase(true, true)]
    [TestCase(true, false)]
    public async Task ResolvedAncestorRenameProbesDescendantsAtTheirFinalPaths(bool movesBack, bool watchDestination)
    {
        using var temporary = new TempDirectory("watch-folder-move-");
        var original = Path.Combine(temporary.Path, "original");
        var destination = Path.Combine(temporary.Path, "destination");
        var final = movesBack ? original : destination;
        Directory.CreateDirectory(Path.Combine(final, "one", ".git"));
        Directory.CreateDirectory(Path.Combine(final, "deep", "two", ".git"));

        var volume = WatchPath.Parse(original).Volume!;
        var batches = new List<VolumeChangeBatch>
        {
            new(volume, [
                new VolumeChangeEntry(original, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(destination, VolumeEntryKind.MovedIn)
            ]) { IsPairedDirectoryRename = true }
        };
        if (movesBack)
        {
            batches.Add(new VolumeChangeBatch(volume, [
                new VolumeChangeEntry(destination, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(original, VolumeEntryKind.MovedIn)
            ])
            { IsPairedDirectoryRename = true });
        }

        var service = new RepositoryWatchService(new ScriptedVolumeChangeSource(batches),
            trackedRoots: [Path.Combine(original, "one"), Path.Combine(original, "deep", "two")],
            searchRoots: watchDestination ? [temporary.Path] : [original])
        {
            DebounceClock = new FakeTimeProvider()
        };
        var events = await DrainAsync(service);

        using var assertions = Assert.EnterMultipleScope();
        Assert.That(events.Take(2), Is.EquivalentTo([
            new RepositoryChangeEvent(Path.Combine(original, "one"), RepositoryChangeKind.Deleted),
            new RepositoryChangeEvent(Path.Combine(original, "deep", "two"), RepositoryChangeKind.Deleted)
        ]));
        Assert.That(events.Skip(2), Is.EquivalentTo([
            new RepositoryChangeEvent(Path.Combine(final, "one"), RepositoryChangeKind.Created),
            new RepositoryChangeEvent(Path.Combine(final, "deep", "two"), RepositoryChangeKind.Created)
        ]));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task PairedRenameThroughIgnoredFolderPreservesOrRetiresDescendants(bool returnsToAdmittedDestination)
    {
        using var temporary = new TempDirectory("watch-folder-ignored-hop-");
        var first = Path.Combine(temporary.Path, "first");
        var middle = Path.Combine(temporary.Path, "middle");
        var ignored = Path.Combine(temporary.Path, "ignored");
        var hop = Path.Combine(ignored, "hop");
        var final = Path.Combine(temporary.Path, "final");
        Directory.CreateDirectory(Path.Combine(middle, "nested", "repo", ".git"));
        Directory.CreateDirectory(Path.Combine(final, "nested", "repo", ".git"));

        var volume = WatchPath.Parse(first).Volume!;
        List<VolumeChangeBatch> batches = returnsToAdmittedDestination
            ? [
                new(volume, [
                    new VolumeChangeEntry(first, VolumeEntryKind.Deleted),
                    new VolumeChangeEntry(hop, VolumeEntryKind.MovedIn)
                ]) { IsPairedDirectoryRename = true },
                new(volume, [
                    new VolumeChangeEntry(hop, VolumeEntryKind.Deleted),
                    new VolumeChangeEntry(final, VolumeEntryKind.MovedIn)
                ]) { IsPairedDirectoryRename = true }
            ]
            : [
                new(volume, [
                    new VolumeChangeEntry(first, VolumeEntryKind.Deleted),
                    new VolumeChangeEntry(middle, VolumeEntryKind.MovedIn)
                ]) { IsPairedDirectoryRename = true },
                new(volume, [
                    new VolumeChangeEntry(middle, VolumeEntryKind.Deleted),
                    new VolumeChangeEntry(hop, VolumeEntryKind.MovedIn)
                ]) { IsPairedDirectoryRename = true }
            ];

        var originalRepo = Path.Combine(first, "nested", "repo");
        var service = new RepositoryWatchService(new ScriptedVolumeChangeSource(batches),
            trackedRoots: [originalRepo],
            searchRoots: [temporary.Path],
            ignoredPaths: [ignored],
            includeTempDirectories: true)
        {
            DebounceClock = new FakeTimeProvider()
        };

        var events = await DrainAsync(service);

        RepositoryChangeEvent[] expected = returnsToAdmittedDestination
            ? [
                new RepositoryChangeEvent(originalRepo, RepositoryChangeKind.Deleted),
                new RepositoryChangeEvent(Path.Combine(final, "nested", "repo"), RepositoryChangeKind.Created)
            ]
            : [new RepositoryChangeEvent(originalRepo, RepositoryChangeKind.Deleted)];
        Assert.That(events, Is.EqualTo(expected));
    }

    [Test]
    public async Task PairedRenameReAdoptsBareRepository()
    {
        using var temporary = new TempDirectory("watch-folder-bare-");
        var first = Path.Combine(temporary.Path, "first");
        var second = Path.Combine(temporary.Path, "second");
        var destinationBare = Path.Combine(second, "mirror.git");
        Directory.CreateDirectory(Path.Combine(destinationBare, "objects"));
        Directory.CreateDirectory(Path.Combine(destinationBare, "refs"));
        await File.WriteAllTextAsync(Path.Combine(destinationBare, "HEAD"), "ref: refs/heads/main\n");

        var volume = WatchPath.Parse(first).Volume!;
        var originalBare = Path.Combine(first, "mirror.git");
        var batches = new List<VolumeChangeBatch>
        {
            new(volume, [
                new VolumeChangeEntry(first, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(second, VolumeEntryKind.MovedIn)
            ]) { IsPairedDirectoryRename = true }
        };
        var clock = new FakeTimeProvider();
        var service = new RepositoryWatchService(new ScriptedVolumeChangeSource(batches),
            trackedRoots: [originalBare],
            searchRoots: [temporary.Path],
            includeTempDirectories: true)
        {
            DebounceClock = clock
        };

        var events = await DrainAsync(service);

        Assert.That(events, Is.EqualTo([
            new RepositoryChangeEvent(originalBare, RepositoryChangeKind.Deleted),
            new RepositoryChangeEvent(destinationBare, RepositoryChangeKind.Created)
        ]));
    }

    [Test]
    public async Task PairedRenameIntoTrackedGitDirectoryDoesNotAdoptDescendant()
    {
        using var temporary = new TempDirectory("watch-folder-inside-git-");
        var staging = Path.Combine(temporary.Path, "staging");
        var outer = Path.Combine(temporary.Path, "outer");
        var archive = Path.Combine(outer, ".git", "archive");
        Directory.CreateDirectory(Path.Combine(outer, ".git"));
        Directory.CreateDirectory(Path.Combine(archive, "child", ".git"));

        var volume = WatchPath.Parse(staging).Volume!;
        var originalChild = Path.Combine(staging, "child");
        var batch = new VolumeChangeBatch(volume, [
            new VolumeChangeEntry(staging, VolumeEntryKind.Deleted),
            new VolumeChangeEntry(archive, VolumeEntryKind.MovedIn)
        ])
        { IsPairedDirectoryRename = true };
        var service = new RepositoryWatchService(new ScriptedVolumeChangeSource([batch]),
            trackedRoots: [outer, originalChild],
            searchRoots: [temporary.Path],
            includeTempDirectories: true)
        {
            DebounceClock = new FakeTimeProvider()
        };

        var events = await DrainAsync(service);

        Assert.That(events, Is.EqualTo([
            new RepositoryChangeEvent(originalChild, RepositoryChangeKind.Deleted),
            new RepositoryChangeEvent(outer, RepositoryChangeKind.Changed)
        ]));
    }

    [Test]
    public async Task PairedRenameCarriesPendingDescendantThroughExactRepositoryRename()
    {
        using var temporary = new TempDirectory("watch-folder-exact-hop-");
        var staging = Path.Combine(temporary.Path, "staging");
        var outer = Path.Combine(temporary.Path, "outer");
        var archive = Path.Combine(outer, "archive");
        var movedChild = Path.Combine(archive, "child");
        var renamedChild = Path.Combine(archive, "renamed");
        Directory.CreateDirectory(Path.Combine(outer, ".git"));
        Directory.CreateDirectory(Path.Combine(renamedChild, ".git"));

        var volume = WatchPath.Parse(staging).Volume!;
        var originalChild = Path.Combine(staging, "child");
        List<VolumeChangeBatch> batches =
        [
            new(volume, [
                new VolumeChangeEntry(staging, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(archive, VolumeEntryKind.MovedIn)
            ]) { IsPairedDirectoryRename = true },
            new(volume, [
                new VolumeChangeEntry(movedChild, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(renamedChild, VolumeEntryKind.MovedIn)
            ]) { IsPairedDirectoryRename = true }
        ];
        var service = new RepositoryWatchService(new ScriptedVolumeChangeSource(batches),
            trackedRoots: [outer, originalChild],
            searchRoots: [temporary.Path],
            includeTempDirectories: true)
        {
            DebounceClock = new FakeTimeProvider()
        };

        var events = await DrainAsync(service);

        Assert.That(events, Is.EqualTo([
            new RepositoryChangeEvent(originalChild, RepositoryChangeKind.Deleted),
            new RepositoryChangeEvent(outer, RepositoryChangeKind.Changed),
            new RepositoryChangeEvent(renamedChild, RepositoryChangeKind.Created)
        ]));
    }

    [Test]
    public async Task PairedRenameCarriesMovedInCandidateThroughLaterAncestorRename()
    {
        using var temporary = new TempDirectory("watch-folder-arrival-hop-");
        var staging = Path.Combine(temporary.Path, "staging");
        var arrivedRepo = Path.Combine(staging, "repo");
        var outer = Path.Combine(temporary.Path, "outer");
        var archive = Path.Combine(outer, "archive");
        var finalRepo = Path.Combine(archive, "repo");
        Directory.CreateDirectory(Path.Combine(outer, ".git"));
        Directory.CreateDirectory(Path.Combine(finalRepo, ".git"));

        var volume = WatchPath.Parse(staging).Volume!;
        List<VolumeChangeBatch> batches =
        [
            new(volume, [new VolumeChangeEntry(arrivedRepo, VolumeEntryKind.MovedIn)]),
            new(volume, [
                new VolumeChangeEntry(staging, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(archive, VolumeEntryKind.MovedIn)
            ]) { IsPairedDirectoryRename = true }
        ];
        var service = new RepositoryWatchService(new ScriptedVolumeChangeSource(batches),
            trackedRoots: [outer],
            searchRoots: [temporary.Path],
            includeTempDirectories: true)
        {
            DebounceClock = new FakeTimeProvider()
        };

        var events = await DrainAsync(service);

        Assert.That(events, Is.EqualTo([
            new RepositoryChangeEvent(outer, RepositoryChangeKind.Changed),
            new RepositoryChangeEvent(finalRepo, RepositoryChangeKind.Created)
        ]));
    }

    [Test]
    public async Task PairedCaseOnlyRenameOfPendingDescendantReportsFinalSpelling()
    {
        using var temporary = new TempDirectory("watch-folder-case-hop-");
        var staging = Path.Combine(temporary.Path, "staging");
        var outer = Path.Combine(temporary.Path, "outer");
        var archive = Path.Combine(outer, "archive");
        var movedChild = Path.Combine(archive, "child");
        var upperChild = Path.Combine(archive, "CHILD");
        Directory.CreateDirectory(Path.Combine(outer, ".git"));
        Directory.CreateDirectory(Path.Combine(upperChild, ".git"));

        var volume = WatchPath.Parse(staging).Volume!;
        var originalChild = Path.Combine(staging, "child");
        List<VolumeChangeBatch> batches =
        [
            new(volume, [
                new VolumeChangeEntry(staging, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(archive, VolumeEntryKind.MovedIn)
            ]) { IsPairedDirectoryRename = true },
            new(volume, [
                new VolumeChangeEntry(movedChild, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(upperChild, VolumeEntryKind.MovedIn)
            ]) { IsPairedDirectoryRename = true }
        ];
        var service = new RepositoryWatchService(new ScriptedVolumeChangeSource(batches),
            trackedRoots: [outer, originalChild],
            searchRoots: [temporary.Path],
            includeTempDirectories: true)
        {
            DebounceClock = new FakeTimeProvider()
        };

        var events = await DrainAsync(service);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(events, Has.Count.EqualTo(3));
            Assert.That(events[2].Kind, Is.EqualTo(RepositoryChangeKind.Created));
            Assert.That(events[2].RepoRoot, Is.EqualTo(upperChild));
        }
    }

    [Test]
    public async Task PairedCaseOnlyRenameFollowedByAncestorRenameReportsFinalSpelling()
    {
        using var temporary = new TempDirectory("watch-folder-case-ancestor-hop-");
        var staging = Path.Combine(temporary.Path, "staging");
        var outer = Path.Combine(temporary.Path, "outer");
        var archive = Path.Combine(outer, "archive");
        var originalChild = Path.Combine(staging, "child");
        var upperChild = Path.Combine(staging, "CHILD");
        var finalChild = Path.Combine(archive, "CHILD");
        Directory.CreateDirectory(Path.Combine(outer, ".git"));
        Directory.CreateDirectory(Path.Combine(finalChild, ".git"));

        var volume = WatchPath.Parse(staging).Volume!;
        List<VolumeChangeBatch> batches =
        [
            new(volume, [
                new VolumeChangeEntry(originalChild, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(upperChild, VolumeEntryKind.MovedIn)
            ]) { IsPairedDirectoryRename = true },
            new(volume, [
                new VolumeChangeEntry(staging, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(archive, VolumeEntryKind.MovedIn)
            ]) { IsPairedDirectoryRename = true }
        ];
        var service = new RepositoryWatchService(new ScriptedVolumeChangeSource(batches),
            trackedRoots: [outer, originalChild],
            searchRoots: [temporary.Path],
            includeTempDirectories: true)
        {
            DebounceClock = new FakeTimeProvider()
        };

        var events = await DrainAsync(service);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(events, Has.Count.EqualTo(3));
            Assert.That(events[2].Kind, Is.EqualTo(RepositoryChangeKind.Created));
            Assert.That(events[2].RepoRoot, Is.EqualTo(finalChild));
        }
    }

    [Test]
    public async Task ExactTrackedRepositoryRenameThroughExcludedFolderThenParentRenameRediscoversRepository()
    {
        using var temporary = new TempDirectory("watch-exact-excluded-hop-");
        var work = Path.Combine(temporary.Path, "work");
        var ignored = Path.Combine(temporary.Path, "ignored");
        var originalRepo = Path.Combine(work, "repo");
        var stagedFolder = Path.Combine(ignored, "staging");
        var stagedRepo = Path.Combine(stagedFolder, "repo");
        var landedFolder = Path.Combine(work, "landed");
        var landedRepo = Path.Combine(landedFolder, "repo");
        Directory.CreateDirectory(Path.Combine(landedRepo, ".git"));

        var volume = WatchPath.Parse(work).Volume!;
        List<VolumeChangeBatch> batches =
        [
            new(volume, [
                new VolumeChangeEntry(originalRepo, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(stagedRepo, VolumeEntryKind.MovedIn)
            ]) { IsPairedDirectoryRename = true },
            new(volume, [
                new VolumeChangeEntry(stagedFolder, VolumeEntryKind.Deleted),
                new VolumeChangeEntry(landedFolder, VolumeEntryKind.MovedIn)
            ]) { IsPairedDirectoryRename = true }
        ];
        var service = new RepositoryWatchService(new ScriptedVolumeChangeSource(batches),
            trackedRoots: [originalRepo],
            searchRoots: [temporary.Path],
            ignoredPaths: [ignored],
            includeTempDirectories: true)
        {
            DebounceClock = new FakeTimeProvider()
        };

        var events = await DrainAsync(service);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(events, Has.Count.EqualTo(2));
            Assert.That(events[0], Is.EqualTo(new RepositoryChangeEvent(originalRepo, RepositoryChangeKind.Deleted)));
            Assert.That(events[1], Is.EqualTo(new RepositoryChangeEvent(landedRepo, RepositoryChangeKind.Created)));
        }
    }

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

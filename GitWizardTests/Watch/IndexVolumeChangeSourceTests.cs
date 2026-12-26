using System.Collections.Concurrent;
using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using MFTLib.Index;
using MFTLibTestExtensions;
using static GitWizardTests.TestSupport.PackedIndexFixture;

namespace GitWizardTests.Watch;

[TestFixture]
[NonParallelizable]
public class IndexVolumeChangeSourceTests
{
    [Test]
    public async Task RealJournalRenameDivergesEntryPathFromChangePath()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        await using var index = await files.OpenMftIndexAsync(scripted, 'X');
        var observed = new TaskCompletionSource<FileChange>(TaskCreationOptions.RunContinuationsAsynchronously);
        index.Changed += change => observed.TrySetResult(change);
        await index.StartWatchingAsync(CancellationToken.None);
        await scripted.WaitForStartAsync('X', 1, CancellationToken.None);
        await scripted.WatchFor('X').PublishBatchAsync([
            Entry(6, 5, "first", SyntheticJournalReason.RenameNewName, true),
            Entry(6, 5, "second", SyntheticJournalReason.RenameNewName, true)
        ], new SyntheticJournalCursor(JournalIdentifier, 1002), TestContext.CurrentContext.CancellationToken);
        var change = await observed.Task;
        await index.StopWatchingAsync(CancellationToken.None);
        await TestContext.Out.WriteLineAsync($"Entry.Path = '{change.Entry.Path}'; Path = '{change.Path}'");
        // This test subscribes to MFTLib's raw FileIndex.Changed event directly, bypassing
        // IndexVolumeChangeSource's drive-letter-root rewrite, so every path here renders
        // MFTLib's real indexed root directory rather than the synthetic "X:\" shape (MFTLib #143).
        var root = index.RootEntry().Path;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(change.Kind, Is.EqualTo(FileChangeKind.Renamed));
            Assert.That(change.Entry.Path, Is.Not.EqualTo(change.Path));
            Assert.That(change.Path, Is.EqualTo(Path.Combine(root, "first")));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(change.Entry.Path, Is.EqualTo(Path.Combine(root, "second")));
            Assert.That(change.PreviousPath, Is.EqualTo(Path.Combine(root, "repo")));
        }
    }

    [TestCase(null)]
    [TestCase("Y:relative", TestName = "Issue370_Watch_RejectsDriveRelativePath")]
    [TestCase("", TestName = "Issue370_Watch_IgnoresEmptySpec")]
    public async Task ReusesMatchingPreparedIndex(string? invalidSpec)
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var connection = new CountingOwner();
        var owner = new MftIndexSession([await files.OpenIndexAsync()], connection, ["X"], new Dictionary<string, string> { ["Z"] = "scan denied" });
        var source = new IndexVolumeChangeSource((_, _, _) =>
            throw new AssertionException("Matching prepared owner must be reused."), owner);
        try
        {
            string[] volumes = invalidSpec is null ? [@"x:\", "X:"] : [@"x:\", "X:", invalidSpec];
            var result = await source.ArmAndCatchUpAsync(volumes, CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Errors["Z"], Is.EqualTo("scan denied"));
                Assert.That(owner.IsDisposed, Is.False);
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(owner.IndexSet.Search(new SearchQuery(".git", NameMatchMode.Exact)).Single().Parent!.Value.Name, Is.EqualTo("repo"));
                Assert.That(owner.Indices.Single().Status.Watch.IsSupported, Is.False);
            }
            await using var reader = source.WatchAsync(CancellationToken.None).GetAsyncEnumerator();
            Assert.That(await reader.MoveNextAsync(), Is.False, "Walk-backed ownership does not start a live pump.");
            await source.DisposeAsync();
            await source.DisposeAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(connection.Disposals, Is.EqualTo(1));
                Assert.That(owner.IsDisposed, Is.True);
            }
            Assert.ThrowsAsync<ObjectDisposedException>(() => source.ArmAndCatchUpAsync(["X"], CancellationToken.None));
        }
        finally
        {
            await source.DisposeAsync();
        }
    }

    [TestCase(@"Y:\repository")]
    [TestCase(@"\\server\share")]
    [Platform("Win")]
    [Category("OsSpecific")]
    public async Task DirectorySpecRequiresAnExactPreparedRootSet(string directory)
    {
        using var files = new PackedIndexFixture();
        var owner = Owner(await files.OpenIndexAsync(), "X");
        IReadOnlyList<string>? requested = null;
        await using var source = new IndexVolumeChangeSource((roots, _, _) =>
        {
            requested = roots;
            return Task.FromResult(new MftIndexSession([], null, roots, new Dictionary<string, string>()));
        }, owner);

        await source.ArmAndCatchUpAsync(["X", directory], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(owner.IsDisposed, Is.True);
            Assert.That(requested, Is.EqualTo(["X", RootKey.FromDirectory(directory).ToString()]));
        }
    }

    [Test]
    public async Task MismatchDisposesAndOpensRequestedDrives()
    {
        using var files = new PackedIndexFixture();
        foreach (var disposePrepared in new[] { false, true })
        {
            var oldOwner = Owner(await files.OpenIndexAsync(), "X");
            if (disposePrepared)
            {
                await oldOwner.DisposeAsync();
            }

            var requested = disposePrepared ? "X" : "Y";
            var fresh = Owner(await files.OpenIndexAsync(), requested);
            var opens = 0;
            await using (var source = new IndexVolumeChangeSource((drives, _, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                Assert.That(oldOwner.IsDisposed, Is.True);
                var expectedDrives = (string[])[requested];
                Assert.That(drives, Is.EqualTo(expectedDrives));
                opens++;
                return Task.FromResult(fresh);
            }, oldOwner))
            {
                await source.ArmAndCatchUpAsync([requested.ToLowerInvariant() + ":"], CancellationToken.None);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(opens, Is.EqualTo(1));
                    Assert.That(fresh.IsDisposed, Is.False);
                }
                Assert.ThrowsAsync<InvalidOperationException>(() =>
                    source.ArmAndCatchUpAsync([requested], CancellationToken.None));
            }
            Assert.That(fresh.IsDisposed, Is.True);
        }
        await using var failedIndex = await FileIndex.OpenAsync(files.WithCache(SyntheticVolumeFacts.Apply(new FileIndexOptions
        {
            Root = (RootKey)new VolumeKey('X'),
            CacheMode = CacheMode.Disabled,
            MftSource = SyntheticIndexSource.Create(new SyntheticMftProducer(_ => throw new IOException("cannot scan X")))
        }, 1, volume: new VolumeKey('X'), volumeRootDirectory: files.TreePath)), CancellationToken.None);
        var failedOwner = Owner(failedIndex, "X");
        await using var failedSource = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(failedOwner));
        var failedArm = await failedSource.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        Assert.That(failedArm.Errors["X"], Is.EqualTo("cannot scan X"));
        var deaths = new List<string>();
        failedSource.SourceDied += deaths.Add;
        await using var reader = failedSource.WatchAsync(CancellationToken.None).GetAsyncEnumerator();
        var failedRead = await reader.MoveNextAsync();
        Assert.That(failedRead, Is.False, "A wholly failed open must stop cleanly.");
        var deathCount = deaths.Count;
        Assert.That(deathCount, Is.EqualTo(1));
        var death = deaths[0];
        Assert.That(death, Is.EqualTo("No requested drives could be watched."));
    }

    [Test]
    public async Task DisposeBeforeArmClosesPreparedOwner()
    {
        using var files = new PackedIndexFixture();
        var connection = new CountingOwner();
        var owner = new MftIndexSession([await files.OpenIndexAsync()], connection, ["X"], new Dictionary<string, string>());
        var opens = 0;
        var source = new IndexVolumeChangeSource((_, _, _) =>
        {
            opens++;
            return Task.FromResult(owner);
        }, owner);
        await source.DisposeAsync();
        await source.DisposeAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(owner.IsDisposed, Is.True);
            Assert.That(connection.Disposals, Is.EqualTo(1));
            Assert.That(opens, Is.Zero);
        }
    }

    [Test]
    public async Task WatchDeliversMutationEvents()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = Owner(await files.OpenMftIndicesAsync(scripted, 'X', 'Y'), "X", "Y");
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        await source.ArmAndCatchUpAsync(["X", "Y"], CancellationToken.None);
        var starts = scripted.Starts;
        using var cancellation = new CancellationTokenSource();
        await using var reader = source.WatchAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        var firstRead = reader.MoveNextAsync().AsTask();
        Assert.That(starts, Is.EquivalentTo([
            new ScriptedWatchStart('X', new SyntheticJournalCursor(JournalIdentifier, NextUsn)),
            new ScriptedWatchStart('Y', new SyntheticJournalCursor(JournalIdentifier, NextUsn))
        ]), "Arming must start the watch.");
        // Routed through IndexVolumeChangeSource, which rewrites every path back onto its own
        // configured drive letter (MFTLib #143), so these stay the pre-existing synthetic shape.
        await scripted.WatchFor('X').PublishBatchAsync([
            Entry(50, 6, "file.txt", SyntheticJournalReason.FileCreate),
            Entry(50, 6, "renamed.txt", SyntheticJournalReason.RenameNewName),
            Entry(50, 6, "renamed.txt", SyntheticJournalReason.FileDelete)
        ], new SyntheticJournalCursor(JournalIdentifier, 1004), TestContext.CurrentContext.CancellationToken);
        var firstReadResult = await firstRead;
        Assert.That(firstReadResult, Is.True);
        var firstBatch = reader.Current;
        Assert.That(firstBatch, Is.EqualTo(firstBatch with { Volume = "X" }));
        var firstEntries = reader.Current.Entries;
        Assert.That(firstEntries, Is.EqualTo([
            new VolumeChangeEntry(@"X:\repo\file.txt", VolumeEntryKind.Created)
        ]));
        var secondRead = await reader.MoveNextAsync();
        Assert.That(secondRead, Is.True);
        var secondEntries = reader.Current.Entries;
        Assert.That(secondEntries, Is.EqualTo([
            new VolumeChangeEntry(@"X:\repo\file.txt", VolumeEntryKind.Deleted),
            new VolumeChangeEntry(@"X:\repo\renamed.txt", VolumeEntryKind.Created)
        ]));
        var thirdRead = await reader.MoveNextAsync();
        Assert.That(thirdRead, Is.True);
        var thirdEntries = reader.Current.Entries;
        Assert.That(thirdEntries.Single(), Is.EqualTo(
            new VolumeChangeEntry(@"X:\repo\renamed.txt", VolumeEntryKind.Deleted)));
        await scripted.WatchFor('Y').PublishBatchAsync([Entry(51, 6, "other.txt", SyntheticJournalReason.FileCreate)], new SyntheticJournalCursor(JournalIdentifier, 1002), TestContext.CurrentContext.CancellationToken);
        Assert.That(await reader.MoveNextAsync(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.Current.Volume, Is.EqualTo("Y"));
            Assert.That(reader.Current.Entries.Single().FullPath, Is.EqualTo(@"Y:\repo\other.txt"));
            Assert.That(owner.IndexSet.Search(new SearchQuery("other.txt", NameMatchMode.Exact), TestContext.CurrentContext.CancellationToken).Single().Parent!.Value.Name, Is.EqualTo("repo"));
        }
    }

    [TestCase(6UL, 9999UL, VolumeEntryKind.Deleted, @"X:\repo\ordinary.txt",
        TestName = "UnresolvedRenameCurrentPath_DeliversPreviousDeletionAndLaterChanges")]
    [TestCase(9999UL, 5UL, VolumeEntryKind.Created, @"X:\moved.txt",
        TestName = "UnresolvedRenamePreviousPath_DeliversCurrentCreationAndLaterChanges")]
    public async Task UnresolvedRenameEndpoint_MapsKnownEndpointAndKeepsWatching(
        ulong initialParent, ulong destinationParent, VolumeEntryKind expectedKind, string expectedPath)
    {
        using var files = new PackedIndexFixture();
        var producer = new SyntheticMftProducer(_ =>
        [
            new SyntheticRow(5, "root", 5) { IsDirectory = true, SequenceNumber = 1 },
            new SyntheticRow(6, "repo", 5) { IsDirectory = true, SequenceNumber = 1 },
            new SyntheticRow(7, ".git", 6) { IsDirectory = true, SequenceNumber = 1 },
            new SyntheticRow(50, "ordinary.txt", (uint)initialParent) { SequenceNumber = 1 }
        ]);
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = Owner(await files.OpenMftIndexAsync(SyntheticIndexSource.Create(producer, scripted), 'X'), "X");
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        await source.ArmAndCatchUpAsync(["X"], TestContext.CurrentContext.CancellationToken);
        await using var reader = source.WatchAsync(TestContext.CurrentContext.CancellationToken).GetAsyncEnumerator();

        await scripted.WatchFor('X').PublishBatchAsync([
            Entry(50, initialParent, "ordinary.txt", SyntheticJournalReason.RenameOldName),
            Entry(50, destinationParent, "moved.txt", SyntheticJournalReason.RenameNewName)
        ], new SyntheticJournalCursor(JournalIdentifier, 1003), TestContext.CurrentContext.CancellationToken);
        await scripted.WatchFor('X').PublishBatchAsync([
            Entry(51, 6, "later.txt", SyntheticJournalReason.FileCreate)
        ], new SyntheticJournalCursor(JournalIdentifier, 1004), TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await reader.MoveNextAsync(), Is.True);
            Assert.That(reader.Current.Entries, Is.EqualTo([new VolumeChangeEntry(expectedPath, expectedKind)]));
            Assert.That(await reader.MoveNextAsync(), Is.True);
            Assert.That(reader.Current.Entries.Single(),
                Is.EqualTo(new VolumeChangeEntry(@"X:\repo\later.txt", VolumeEntryKind.Created)));
        }
    }

    [Test]
    public async Task UnresolvedChangeWithoutPaths_LogsAndDeliversLaterChanges()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = Owner(await files.OpenMftIndexAsync(scripted, 'X'), "X");
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        var messages = new ConcurrentQueue<string>();
        var previousMethod = GitWizardLog.LogMethod;
        var previousSilent = GitWizardLog.SilentMode;
        var previousVerbose = GitWizardLog.VerboseMode;
        using var sandbox = new LocalFilesSandbox();
        try
        {
            GitWizardLog.LogMethod = message => messages.Enqueue(message ?? string.Empty);
            GitWizardLog.SilentMode = false;
            GitWizardLog.VerboseMode = true;
            await source.ArmAndCatchUpAsync(["X"], TestContext.CurrentContext.CancellationToken);
            await using var reader = source.WatchAsync(TestContext.CurrentContext.CancellationToken).GetAsyncEnumerator();
            var pending = reader.MoveNextAsync().AsTask();
            await scripted.WatchFor('X').PublishBatchAsync([
                Entry(50, 9999, "orphaned", SyntheticJournalReason.FileCreate)
            ], new SyntheticJournalCursor(JournalIdentifier, 1002), TestContext.CurrentContext.CancellationToken);
            await scripted.WatchFor('X').PublishBatchAsync([
                Entry(51, 6, "later.txt", SyntheticJournalReason.FileCreate)
            ], new SyntheticJournalCursor(JournalIdentifier, 1003), TestContext.CurrentContext.CancellationToken);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(await pending, Is.True);
                Assert.That(reader.Current.Entries.Single(),
                    Is.EqualTo(new VolumeChangeEntry(@"X:\repo\later.txt", VolumeEntryKind.Created)));
                Assert.That(messages.Any(message => message.Contains("orphaned") && message.Contains('X')), Is.True);
            }
        }
        finally
        {
            GitWizardLog.LogMethod = previousMethod;
            GitWizardLog.SilentMode = previousSilent;
            GitWizardLog.VerboseMode = previousVerbose;
            GitWizardLog.CloseCurrentLogFile();
        }
    }

    [Test]
    public Task OrdinaryFileModificationHydratesOmittedRow() =>
        AssertHydrationAsync(SyntheticJournalReason.DataOverwrite, VolumeEntryKind.Modified);

    [Test]
    public Task OrdinaryFileDeletionHydratesOmittedRow() =>
        AssertHydrationAsync(SyntheticJournalReason.FileDelete, VolumeEntryKind.Deleted);

    static async Task AssertHydrationAsync(SyntheticJournalReason reason, VolumeEntryKind expected)
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        await File.WriteAllTextAsync(Path.Combine(files.TreePath, "repo", "ordinary.txt"), "omitted by profile");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = Owner(await files.OpenMftIndexAsync(scripted, 'X'), "X");
        Assert.That(owner.IndexSet.Search(new SearchQuery("ordinary.txt", NameMatchMode.Exact)), Is.Empty);
        var observed = new TaskCompletionSource<FileChange>(TaskCreationOptions.RunContinuationsAsynchronously);
        owner.Indices.Single().Changed += change => observed.TrySetResult(change);
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        await using var reader = source.WatchAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        var pending = reader.MoveNextAsync().AsTask();
        await scripted.WaitForStartAsync('X', 1, CancellationToken.None);
        await scripted.WatchFor('X').PublishBatchAsync([Entry(50, 6, "ordinary.txt", reason)], new SyntheticJournalCursor(JournalIdentifier, 1002), TestContext.CurrentContext.CancellationToken);
        Assert.That(await pending, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.Current.Volume, Is.EqualTo("X"));
            // Routed through IndexVolumeChangeSource, which rewrites this back onto its own
            // configured drive letter (MFTLib #143), so this stays the pre-existing synthetic shape.
            Assert.That(reader.Current.Entries.Single(), Is.EqualTo(new VolumeChangeEntry(@"X:\repo\ordinary.txt", expected)));
        }
        var change = await observed.Task;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(change.Entry.Name, Is.EqualTo("ordinary.txt"));
            Assert.That(change.Entry.IsDirectory, Is.False);
            Assert.That(change.Entry.Parent!.Value.Name, Is.EqualTo("repo"));
            Assert.That(change.Entry.IsDeleted, Is.EqualTo(expected == VolumeEntryKind.Deleted));
        }
    }

    [Test]
    public async Task CancellationStopsPumpAndCompletesReader()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        foreach (var disposeSource in new[] { false, true })
        {
            var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
            var owner = Owner(await files.OpenMftIndexAsync(scripted, 'X'), "X");
            var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
            var deaths = 0;
            source.SourceDied += _ => deaths++;
            try
            {
                await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
                using var cancellation = new CancellationTokenSource();
                await using var reader = source.WatchAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token);
                var pending = reader.MoveNextAsync().AsTask();
                await scripted.WaitForStartAsync('X', 1, CancellationToken.None);
                if (disposeSource)
                {
                    await source.DisposeAsync();
                    var pendingResult = await pending;
                    Assert.That(pendingResult, Is.False);
                    var disposed = owner.IsDisposed;
                    Assert.That(disposed, Is.True);
                }
                else
                {
                    await cancellation.CancelAsync();
                    Assert.CatchAsync<OperationCanceledException>(async () => await pending);
                }

                var readEnded = await scripted.WatchFor('X').ReadEnded;
                Assert.That(readEnded, Is.True);
                var deathCount = deaths;
                Assert.That(deathCount, Is.Zero);
                await source.DisposeAsync();
                Assert.That(owner.IsDisposed, Is.True);
            }
            finally
            {
                await source.DisposeAsync();
            }
        }
    }

    [Test]
    public async Task FreshOpen_ReportsScanProgressWithDriveOrdinal()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var owner = Owner(await files.OpenIndexAsync(), "X", "Y");
        IProgress<IndexScanProgress>? capturedProgress = null;
        await using var source = new IndexVolumeChangeSource((drives, progress, _) =>
        {
            Assert.That(drives, Is.EqualTo(["X", "Y"]));
            capturedProgress = progress;
            return Task.FromResult(owner);
        });
        var samples = new List<VolumeScanProgress>();
        source.ScanProgress += samples.Add;

        await source.ArmAndCatchUpAsync([@"x:\", "Y:"], CancellationToken.None);

        Assert.That(capturedProgress, Is.Not.Null);
        capturedProgress!.Report(SyntheticNotifications.CreateIndexScanProgress(new VolumeKey('y'), IndexScanPhase.Scanning, 600_000, expectedRowCount: 1_200_000));
        Assert.That(samples, Is.EqualTo([
            new VolumeScanProgress("Y", 2, 2, 600_000u, 1_200_000u)
        ]));
    }
}

using GitWizard.Watch;
using GitWizardTests.TestSupport;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.Watch;

// Failures and races while a recovered drive's repository markers are being read.
[TestFixture]
public class IndexVolumeChangeSourceRecoveryCaptureTests : IndexVolumeChangeSourceRecoveryFixture
{
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task FailedMarkerPath_DeclinesTheEntireCapture(bool failBaseline, bool invalidOperation)
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("firstrepo");
        files.AddMarker("lastrepo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = PackedIndexFixture.Owner(await files.OpenMftIndexAsync(scripted, 'X'), "X");
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        source.StartStartupBuffering();
        Exception failure = invalidOperation
            ? new InvalidOperationException("The drive block has no configured root.")
            : new InvalidDataException("The parent chain exceeds the supported depth.");
        var pathsRead = new List<string>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanStarted = HoldRecoveryScan(files, release.Task);
        if (failBaseline)
        {
            source.RepositoryMarkerReadingForTest = FailLastPath;
        }

        scripted.WatchFor('X').FailVolume(new IOException("X failed"));
        await scanStarted;
        source.RepositoryMarkerReadingForTest = failBaseline ? null : FailLastPath;
        release.SetResult();
        await WaitForRecoveredWorkAsync(source, owner.Indices.Single());

        Assert.That(pathsRead.Select(Path.GetFileName), Is.EqualTo([".git", ".git"]),
            "The failure occurs after one marker has already been materialized.");
        var buffered = source.CompleteStartupBuffer();
        Assert.That(buffered, Is.Empty, "A partial inventory must never become repository events.");
        var foundReadiness = source.Readiness.TryGet("X", out var readiness);
        Assert.That(foundReadiness, Is.True);
        var readinessState = readiness!.State;
        Assert.That(readinessState, Is.EqualTo(VolumeWatchState.Excluded));
        var exclusionReason = readiness.ExclusionReason;
        Assert.That(exclusionReason, Is.EqualTo(failure.Message));
        return;

        void FailLastPath(FileEntry entry)
        {
            pathsRead.Add(entry.Path);
            if (entry.Parent!.Value.Name == "lastrepo")
            {
                throw failure;
            }
        }
    }

    [Test]
    public async Task DisposalDuringTheLastMarkerRead_DeclinesReconciliationWithoutFailingTheStream()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("firstrepo");
        files.AddMarker("lastrepo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = PackedIndexFixture.Owner(await files.OpenMftIndexAsync(scripted, 'X'), "X");
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        source.StartStartupBuffering();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanStarted = HoldRecoveryScan(files, release.Task);
        scripted.WatchFor('X').FailVolume(new IOException("X failed"));
        await scanStarted;
        var pathsRead = new List<string>();
        source.RepositoryMarkerReadingForTest = entry =>
        {
            pathsRead.Add(entry.Path);
            ObjectDisposedException.ThrowIf(entry.Parent!.Value.Name == "lastrepo", typeof(FileEntry));
        };
        release.SetResult();
        await WaitForRecoveredWorkAsync(source, owner.Indices.Single());

        Assert.That(pathsRead, Has.Count.EqualTo(2));
        var buffered = source.CompleteStartupBuffer();
        Assert.That(buffered, Is.Empty);
        var foundReadiness = source.Readiness.TryGet("X", out var readiness);
        Assert.That(foundReadiness, Is.True);
        var readinessState = readiness!.State;
        Assert.That(readinessState, Is.EqualTo(VolumeWatchState.CatchingUp),
            "Disposal must reach the declined-capture handler, not publish CaughtUp or fail the stream.");

        // A later Live event proves disposal was handled as a declined read rather than a stream failure.
        source.RepositoryMarkerReadingForTest = null;
        await using var reader = source.WatchAsync(CancellationToken.None).GetAsyncEnumerator();
        var marker = owner.IndexSet.Search(new SearchQuery(".git", NameMatchMode.Exact))[0];
        await scripted.WatchFor('X').PublishBatchAsync([
            PackedIndexFixture.Entry(marker.RecordKey.RecordNumber, marker.Parent!.Value.RecordKey.RecordNumber,
                ".git", SyntheticJournalReason.FileDelete, directory: true)
        ], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1002), TestContext.CurrentContext.CancellationToken);
        var delivered = await reader.MoveNextAsync().AsTask();
        Assert.That(delivered, Is.True);
        var deletedEntry = reader.Current.Entries.Single();
        Assert.That(deletedEntry.Kind, Is.EqualTo(VolumeEntryKind.Deleted));
    }

    [Test]
    public async Task DeletionDuringRecoveryPathRead_SkipsTheDeletedMarkerAndCatchesUp()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("deletedrepo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = PackedIndexFixture.Owner(await files.OpenMftIndexAsync(scripted, 'X'), "X");
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanStarted = HoldRecoveryScan(files, release.Task);
        scripted.WatchFor('X').FailVolume(new IOException("X failed"));
        await scanStarted;
        source.RepositoryMarkerReadingForTest = entry =>
        {
            if (entry.Parent!.Value.Name != "deletedrepo")
            {
                return;
            }

            _ = scripted.WatchFor('X').QueueBatchAsync([
                PackedIndexFixture.Entry(entry.RecordKey.RecordNumber,
                    entry.Parent!.Value.RecordKey.RecordNumber, ".git", SyntheticJournalReason.FileDelete, directory: true)
            ], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1003));
            FileIndexTestAccess.WaitForWatchCondition(owner.Indices.Single(),
                () => entry.IsDeleted, CancellationToken.None);
        };
        await using var reader = source.WatchAsync(CancellationToken.None).GetAsyncEnumerator();
        release.SetResult();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await reader.MoveNextAsync(), Is.True);
            Assert.That(reader.Current.Entries, Is.EqualTo([
                new VolumeChangeEntry(@"X:\deletedrepo\.git", VolumeEntryKind.Deleted)
            ]));
        }

        await WaitForRecoveredWorkAsync(source, owner.Indices.Single());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.Readiness.TryGet("X", out var readiness), Is.True);
            Assert.That(readiness!.State, Is.EqualTo(VolumeWatchState.CaughtUp));
        }
    }

    [Test]
    public async Task RowReuseDuringRecoveryPathRead_PreservesReconciliationCaughtUpAndLaterLiveDelivery()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("supersededrepo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = PackedIndexFixture.Owner(await files.OpenMftIndexAsync(scripted, 'X'), "X");
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanStarted = HoldRecoveryScan(files, release.Task);
        scripted.WatchFor('X').FailVolume(new IOException("X failed"));
        await scanStarted;
        files.AddMarker("newrepo");
        Task? reuseDelivered = null;
        source.RepositoryMarkerReadingForTest = entry =>
        {
            if (entry.Parent!.Value.Name != "supersededrepo")
            {
                return;
            }

            var deletion = PackedIndexFixture.Entry(entry.RecordKey.RecordNumber,
                entry.Parent!.Value.RecordKey.RecordNumber, ".git", SyntheticJournalReason.FileDelete, directory: true);
            reuseDelivered = scripted.WatchFor('X').QueueBatchAsync([
                deletion,
                deletion with { SequenceNumber = 2, FileName = "replacement", Reason = SyntheticJournalReason.FileCreate,
                    Usn = 1002 }
            ], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1003));
            FileIndexTestAccess.WaitForWatchCondition(owner.Indices.Single(),
                () => owner.IndexSet.Search(new SearchQuery("replacement", NameMatchMode.Exact)).Count == 1,
                CancellationToken.None);
            var deleted = entry.IsDeleted;
            Assert.That(deleted, Is.True);
            Assert.Throws<InvalidOperationException>(() => _ = entry.Path,
                "The selected handle must be superseded before the production path read.");
        };
        await using var reader = source.WatchAsync(CancellationToken.None).GetAsyncEnumerator();
        release.SetResult();

        var reconciled = await reader.MoveNextAsync().AsTask();
        Assert.That(reconciled, Is.True);
        var reconciliationEntries = reader.Current.Entries;
        Assert.That(reconciliationEntries, Is.EquivalentTo([
            new VolumeChangeEntry(@"X:\supersededrepo\.git", VolumeEntryKind.Deleted),
            new VolumeChangeEntry(@"X:\newrepo\.git", VolumeEntryKind.Created)
        ]));
        await WaitForRecoveredWorkAsync(source, owner.Indices.Single());
        var foundReadiness = source.Readiness.TryGet("X", out var readiness);
        Assert.That(foundReadiness, Is.True);
        var readinessState = readiness!.State;
        Assert.That(readinessState, Is.EqualTo(VolumeWatchState.CaughtUp));
        var reuseTask = reuseDelivered;
        Assert.That(reuseTask, Is.Not.Null);
        await reuseTask!;
        var reusedDeletion = await reader.MoveNextAsync().AsTask();
        Assert.That(reusedDeletion, Is.True);
        var reusedDeletionEntry = reader.Current.Entries.Single();
        Assert.That(reusedDeletionEntry, Is.EqualTo(
            new VolumeChangeEntry(@"X:\supersededrepo\.git", VolumeEntryKind.Deleted)));

        var replacement = await reader.MoveNextAsync().AsTask();
        Assert.That(replacement, Is.True);
        var replacementEntry = reader.Current.Entries.Single();
        Assert.That(replacementEntry, Is.EqualTo(
            new VolumeChangeEntry(@"X:\supersededrepo\replacement", VolumeEntryKind.Created)));

        var marker = owner.IndexSet.Search(new SearchQuery(".git", NameMatchMode.Exact)).Single();
        await scripted.WatchFor('X').PublishBatchAsync([
            PackedIndexFixture.Entry(marker.RecordKey.RecordNumber, marker.Parent!.Value.RecordKey.RecordNumber,
                ".git", SyntheticJournalReason.FileDelete, directory: true) with { Usn = 1004 }
        ], new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, 1005), TestContext.CurrentContext.CancellationToken);
        var finalDelivery = await reader.MoveNextAsync().AsTask();
        Assert.That(finalDelivery, Is.True);
        var finalEntry = reader.Current.Entries.Single();
        Assert.That(finalEntry, Is.EqualTo(
            new VolumeChangeEntry(@"X:\newrepo\.git", VolumeEntryKind.Deleted)));
    }
}

using GitWizard.Watch;
using GitWizardTests.TestSupport;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.Watch;

[TestFixture]
public class IndexVolumeChangeSourceBareRecoveryTests
{
    [Test]
    public async Task RecoveredDrive_ReconcilesBareRepositoriesChangedWhileItsWatchWasDown()
    {
        using var files = new PackedIndexFixture();
        files.AddBareRepository("oldrepo");
        files.AddBareRepository("keptrepo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = PackedIndexFixture.Owner(await files.OpenMftIndexAsync(scripted, 'X'), "X");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        files.BeforeProduceAsync = (_, token) => release.Task.WaitAsync(token);
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        using var signals = new WatchSignals(source, owner.Indices);
        await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        source.StartStartupBuffering();

        scripted.WatchFor('X').FailVolume(new IOException("X failed"));
        await signals.WhenAsync(() => owner.Indices.Single().Status.Watch.State == WatchState.Recovering);
        await signals.WhenAsync(() => source.Readiness.TryGet("X", out var catchingUp) &&
            catchingUp.State != VolumeWatchState.CaughtUp);
        Directory.Delete(Path.Combine(files.TreePath, "oldrepo"), recursive: true);
        files.AddBareRepository("newrepo");
        release.SetResult();
        await signals.WhenAsync(() => source.Readiness.TryGet("X", out var status) &&
            status.State == VolumeWatchState.CaughtUp);
        await source.WaitForCatchUpWorkForTestAsync();

        var entries = source.CompleteStartupBuffer().SelectMany(batch => batch.Entries);
        Assert.That(entries, Is.EquivalentTo([
            new VolumeChangeEntry(@"X:\oldrepo", VolumeEntryKind.Deleted),
            new VolumeChangeEntry(@"X:\newrepo\HEAD", VolumeEntryKind.Created),
            new VolumeChangeEntry(@"X:\keptrepo\HEAD", VolumeEntryKind.Modified)
        ]));
    }

    [Test]
    public async Task RecoveredDrive_WatchServiceEmitsCreatedDeletedAndChangedForBareRepositories()
    {
        using var files = new PackedIndexFixture();
        files.AddBareRepository("oldrepo");
        files.AddBareRepository("keptrepo");
        var scripted = new ScriptedWatchSource { CatchUpOnStart = true };
        var owner = PackedIndexFixture.Owner(await files.OpenMftIndexAsync(scripted, 'X'), "X");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        files.BeforeProduceAsync = (_, token) => release.Task.WaitAsync(token);
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        using var signals = new WatchSignals(source, owner.Indices);
        var treePath = files.TreePath;
        var service = new RepositoryWatchService(source, [@"X:\oldrepo", @"X:\keptrepo"], [@"X:\"],
            TimeSpan.Zero, includeTempDirectories: true)
        {
            CandidateExists = (path, kind) =>
                path.StartsWith(@"X:\", StringComparison.OrdinalIgnoreCase) &&
                RepositoryCandidateProbe.Exists(Path.Combine(treePath, path[3..]), kind)
        };
        using var cancellation = new CancellationTokenSource();
        var events = new List<RepositoryChangeEvent>();
        var run = ConsumeAsync(service, events, signals, cancellation.Token);
        await signals.WhenAsync(() => source.Readiness.TryGet("X", out var status) && status.State == VolumeWatchState.CaughtUp);

        var recoveredCaughtUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.VolumeReadinessChanged += snapshot =>
        {
            if (snapshot.TryGet("X", out var status) && status.State == VolumeWatchState.CaughtUp)
            {
                recoveredCaughtUp.TrySetResult();
            }
        };
        scripted.WatchFor('X').FailVolume(new IOException("X failed"));
        await signals.WhenAsync(() => owner.Indices.Single().Status.Watch.State == WatchState.Recovering);
        await signals.WhenAsync(() => source.Readiness.TryGet("X", out var catchingUp) &&
            catchingUp.State != VolumeWatchState.CaughtUp);
        Directory.Delete(Path.Combine(files.TreePath, "oldrepo"), recursive: true);
        files.AddBareRepository("newrepo");
        release.SetResult();

        await recoveredCaughtUp.Task.WaitAsync(TestContext.CurrentContext.CancellationToken);
        await signals.WhenAsync(() =>
        {
            lock (events)
            {
                return events.Count >= 3;
            }
        });
        RepositoryChangeEvent[] observed;
        lock (events)
        {
            observed = [.. events];
        }

        Assert.That(observed, Is.EquivalentTo([
            new RepositoryChangeEvent(@"X:\newrepo", RepositoryChangeKind.Created),
            new RepositoryChangeEvent(@"X:\oldrepo", RepositoryChangeKind.Deleted),
            new RepositoryChangeEvent(@"X:\keptrepo", RepositoryChangeKind.Changed)
        ]));

        await cancellation.CancelAsync();
        await run;
    }

    static async Task ConsumeAsync(RepositoryWatchService service, List<RepositoryChangeEvent> events,
        WatchSignals signals, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var change in service.RunAsync(cancellationToken))
            {
                lock (events)
                {
                    events.Add(change);
                }

                signals.Notify();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The test ends the run by cancelling it.
        }
    }
}

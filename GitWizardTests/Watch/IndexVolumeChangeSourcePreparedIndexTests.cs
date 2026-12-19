using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.Watch;

[TestFixture]
public class IndexVolumeChangeSourcePreparedIndexTests
{
    [Test]
    public async Task MatchingVolumes_AdoptsIndexWithoutOpening()
    {
        await using var fixture = new IndexOwnerFixture();
        await fixture.StartAsync();
        await using var source = new IndexVolumeChangeSource((_, _, _) =>
            throw new AssertionException("Prepared index must be reused"), fixture.Owner);
        var result = await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Errors, Is.Empty);
            Assert.That(fixture.Owner.IsDisposed, Is.False);
        }
    }

    [Test]
    public Task VolumeMismatch_DisposesPreparedIndexAndFallsBack() => AssertFallbackAsync(false);

    [Test]
    public Task DisposedIndex_FallsBack() => AssertFallbackAsync(true);

    static async Task AssertFallbackAsync(bool disposeFirst)
    {
        await using var fixture = new IndexOwnerFixture();
        await fixture.StartAsync();
        await AssertFallbackCoreAsync(fixture, disposeFirst);
    }

    static async Task AssertFallbackCoreAsync(IndexOwnerFixture fixture, bool disposeFirst)
    {
        if (disposeFirst)
        {
            await fixture.Owner.DisposeAsync();
        }

        var opens = 0;
        await using var source = new IndexVolumeChangeSource((drives, _, _) =>
        {
            opens++;
            Assert.That(fixture.Owner.IsDisposed, Is.True);
            var expectedDrives = (string[])(disposeFirst ? ["X"] : ["X", "Y"]);
            Assert.That(drives, Is.EqualTo(expectedDrives));
            throw new InvalidOperationException("Fresh open failed");
        }, fixture.Owner);
        Assert.ThrowsAsync<InvalidOperationException>(() => source.ArmAndCatchUpAsync(
            disposeFirst ? ["X"] : ["X", "Y"], CancellationToken.None));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(opens, Is.EqualTo(1));
            Assert.That(fixture.ConnectionDisposals, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task StrictPreparedSource_MismatchRefusesFreshOpen()
    {
        await using var fixture = new IndexOwnerFixture();
        await fixture.StartAsync();
        await using var source = IndexVolumeChangeSource.CreatePrepared(fixture.Owner);

        var failure = Assert.ThrowsAsync<InvalidOperationException>(() =>
            source.ArmAndCatchUpAsync(["Y"], CancellationToken.None));

        Assert.That(failure!.Message, Is.EqualTo("Strict prepared source cannot open a new session."));
    }

    [Test]
    public async Task CancellationAfterOpen_DisposesTheFreshOwner()
    {
        using var cancellation = new CancellationTokenSource();
        var owner = new MftIndexSession([], null, ["X"], new Dictionary<string, string>());
        await AssertCancellationAfterOpenDisposesOwnerAsync(cancellation, owner);
        Assert.That(owner.IsDisposed, Is.True);
    }

    static async Task AssertCancellationAfterOpenDisposesOwnerAsync(
        CancellationTokenSource cancellation, MftIndexSession owner)
    {
        await using var source = new IndexVolumeChangeSource(async (_, _, _) =>
        {
            await cancellation.CancelAsync();
            return owner;
        });

        Assert.CatchAsync<OperationCanceledException>(async () =>
            await source.ArmAndCatchUpAsync(["X"], cancellation.Token));
    }

    [Test]
    public async Task CancellationDuringCatchUp_DisposesTheOwner()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var scripted = new ScriptedWatchSource();
        var owner = PackedIndexFixture.Owner(await files.OpenMftIndexAsync(scripted, 'X'), "X");
        await using var source = new IndexVolumeChangeSource((_, _, _) => Task.FromResult(owner));
        using var cancellation = new CancellationTokenSource();
        var arming = source.ArmAndCatchUpAsync(["X"], cancellation.Token);
        await source.PumpStarted.WaitAsync(TestContext.CurrentContext.CancellationToken);

        await cancellation.CancelAsync();

        Assert.CatchAsync<OperationCanceledException>(async () => await arming);
        Assert.That(owner.IsDisposed, Is.True);
    }

    [Test]
    public async Task NeverArmed_DisposesPreparedIndex()
    {
        await using var fixture = new IndexOwnerFixture();
        await fixture.StartAsync();
        var source = new IndexVolumeChangeSource((_, _, _) =>
            throw new AssertionException("Must not open"), fixture.Owner);
        await source.DisposeAsync();
        await source.DisposeAsync();
        Assert.That(fixture.ConnectionDisposals, Is.EqualTo(1));
    }

    [Test]
    public async Task PreparedIndex_ReplaysFromArmedCursorWithResolvedPaths()
    {
        var entry = new SyntheticJournalRecord
        {
            RecordNumber = 44,
            ParentRecordNumber = 42,
            SequenceNumber = 1,
            Usn = 1001,
            Timestamp = PackedIndexFixture.CompletionTimestamp,
            FileAttributes = FileAttributes.Directory,
            Reason = SyntheticJournalReason.FileCreate,
            FileName = "child"
        };
        await using var broker = new BlockBrokerFixture([entry]);
        broker.WatchEntries = [entry];
        var owner = await MftIndexSession.OpenAsync([broker.Drive('X')], broker.CreateSession(),
            broker.CacheDirectory, null, CancellationToken.None, configureOptions: broker.ConfigureOptions);
        await using var source = new IndexVolumeChangeSource((_, _, _) =>
            throw new AssertionException("Must reuse owner"), owner);
        await source.ArmAndCatchUpAsync(["X"], CancellationToken.None);
        using var timeout = new CancellationTokenSource();
        await using var reader = source.WatchAsync(timeout.Token).GetAsyncEnumerator(timeout.Token);
        Assert.That(await reader.MoveNextAsync(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.Current.Volume, Is.EqualTo("X"));
            // Routed through IndexVolumeChangeSource, which rewrites this back onto its own
            // configured drive letter (MFTLib #143), so this stays the pre-existing synthetic shape.
            Assert.That(reader.Current.Entries.Single().FullPath, Is.EqualTo(@"X:\code\repo\child"));
            Assert.That(owner.IndexSet.Search(new SearchQuery("child", NameMatchMode.Exact), TestContext.CurrentContext.CancellationToken).Single().Parent!.Value.Name, Is.EqualTo("repo"));
            Assert.That(broker.ConnectionCount, Is.EqualTo(1));
        }
        var started = await broker.WatchStarted.WaitAsync(timeout.Token);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(started.Drive, Is.EqualTo("X"));
            Assert.That(started.Since, Is.EqualTo(new SyntheticJournalCursor(100UL, 1000L)));
        }
    }
}

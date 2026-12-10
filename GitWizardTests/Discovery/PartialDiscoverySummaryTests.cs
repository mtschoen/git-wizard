using GitWizard;
using GitWizardTests.TestSupport;
using MFTLib.Index;

namespace GitWizardTests.Discovery;

[TestFixture]
public class PartialDiscoverySummaryTests
{
    static MftRootStatus Status(string drive, RootKey root, uint deniedSubtrees,
        ProducerKind producer = ProducerKind.Mft, bool capacityExhausted = false)
    {
        var block = MFTLibTestExtensions.SyntheticNotifications.CreateRootBlockStatus(
            BlockOrigin.ProducedByScan, 1, capacityExhausted, PackedIndexFixture.CompletionTimestamp) with
        { AccessDeniedSubtreeCount = deniedSubtrees };
        var status = MFTLibTestExtensions.SyntheticNotifications.CreateRootStatus(root, RootState.Ready, block, null) with
        { Producer = producer };
        return new MftRootStatus(drive, status, null);
    }

    static DiscoveryInventory BuildInventory(IReadOnlyDictionary<string, string> expansionErrors)
    {
        var request = new DiscoveryRequest(new GitWizardConfiguration(), DiscoveryPurpose.Ordinary, false, false, []);
        var scope = DiscoveryScope.CreateExpanded(request, [@"c:\", @"d:\"], [], [], expansionErrors);
        var accumulator = new DiscoveryAccumulator(scope, new List<string> { @"d:\repos\one" });
        accumulator.RecordDriveStatuses(
        [
            Status("C", RootKeyProjection.ParseRootKeys([@"c:\"]).Single(), deniedSubtrees: 19),
            Status("D", RootKeyProjection.ParseRootKeys([@"d:\"]).Single(), deniedSubtrees: 0)
        ]);
        accumulator.AddIndexedObservations(false, DiscoverySource.Scan, null);
        return accumulator.BuildInventory(DiscoveryRoute.Indexed, []);
    }

    [Test]
    public void FromInventory_AccessDeniedSubtrees_CarriesTheCountAndNoNames()
    {
        var inventory = BuildInventory(new Dictionary<string, string>());

        var summary = PartialDiscoverySummary.FromInventory(inventory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Partial));
            Assert.That(inventory.AccessDeniedSubtreeCounts["C"], Is.EqualTo(19));
            Assert.That(summary, Is.Not.Null);
            Assert.That(summary!.Complete, Is.False);
            Assert.That(summary.MissingSearchPaths, Is.Empty);
            Assert.That(summary.FailedRoots, Has.Count.EqualTo(1));
            Assert.That(summary.FailedRoots[0].Root, Is.EqualTo("C"));
            Assert.That(summary.FailedRoots[0].AccessDeniedSubtreeCount, Is.EqualTo(19));
        }
    }

    [Test]
    public void FromInventory_MissingSearchPath_IsListedOnceAndNotAsAFailedRoot()
    {
        var missing = @"h:\missing";
        var inventory = BuildInventory(new Dictionary<string, string> { [missing] = "Search path does not exist" });

        var summary = PartialDiscoverySummary.FromInventory(inventory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary!.MissingSearchPaths, Is.EqualTo([missing]));
            Assert.That(summary.FailedRoots.Select(root => root.Root), Is.EqualTo(["C"]));
        }
    }

    [Test]
    public void FromInventory_PosixRootsDifferingOnlyByCase_ReportDistinctFailures_Issue778()
    {
        const string missing = "/search/WALK";
        const string lower = "/search/walk";
        const string mixed = "/search/Walk";
        var request = new DiscoveryRequest(new GitWizardConfiguration(), DiscoveryPurpose.Ordinary, false, true, []);
        var scope = DiscoveryScope.CreateExpanded(request, [missing, lower, mixed], [], [],
            new Dictionary<string, string> { [missing] = "Search path does not exist" });
        var accumulator = new DiscoveryAccumulator(scope, new List<string>());
        accumulator.AddCrawlResult(lower, new RecursiveDiscovery([lower + "/repo"], [],
            new Dictionary<string, string> { [lower] = "Access denied" })
        { AccessDeniedSubtreeCount = 1 }, DiscoverySource.Recursive);
        accumulator.AddCrawlResult(mixed, new RecursiveDiscovery([], [],
            new Dictionary<string, string> { [mixed] = "Access denied" })
        { AccessDeniedSubtreeCount = 2 }, DiscoverySource.Recursive);

        var summary = PartialDiscoverySummary.FromInventory(accumulator.BuildInventory(DiscoveryRoute.RecursiveOnly, []));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary!.MissingSearchPaths, Is.EqualTo([missing]));
            Assert.That(summary.FailedRoots.Select(root => (root.Root, root.AccessDeniedSubtreeCount)),
                Is.EquivalentTo([(lower, 1), (mixed, 2)]));
        }
    }

    [Test]
    public void FromInventory_CompleteDiscovery_ReturnsNull()
    {
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.CompleteNonempty,
            Route = DiscoveryRoute.Indexed,
            Paths = [],
            RequestedNtfsDrives = [],
            Observations = [],
            RootStatuses = [],
            Errors = new Dictionary<string, string>(),
            WatchExcludedRoots = []
        };

        Assert.That(PartialDiscoverySummary.FromInventory(inventory), Is.Null);
    }

    [TestCase(ProducerKind.Enumeration, false, false, true)]
    [TestCase(ProducerKind.Enumeration, true, false, false)]
    [TestCase(ProducerKind.Enumeration, false, true, false)]
    [TestCase(ProducerKind.Mft, false, false, false)]
    public void RecordDriveStatuses_DeniedSubtrees_QueriesOnlyReadyWalkWithoutOtherFailuresAndKeepsObservationIncomplete(
        ProducerKind producer, bool capacityExhausted, bool priorError, bool expectedQueryable)
    {
        var request = new DiscoveryRequest(new GitWizardConfiguration(), DiscoveryPurpose.Ordinary, false, true, []);
        var scope = DiscoveryScope.CreateExpanded(request, [@"c:\"], [], []);
        var accumulator = new DiscoveryAccumulator(scope, new List<string>());
        if (priorError)
        {
            accumulator.Errors["C"] = "The drive rescan failed.";
        }

        accumulator.RecordDriveStatuses(
            [Status("C", RootKeyProjection.ParseRootKeys([@"c:\"]).Single(), 2, producer, capacityExhausted)]);
        accumulator.AddIndexedObservations(false, DiscoverySource.Scan, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accumulator.QueryableDrives.Contains("C"), Is.EqualTo(expectedQueryable));
            Assert.That(accumulator.ObservedDrives, Is.Empty);
            Assert.That(accumulator.Observations.Single().Complete, Is.False);
        }
    }
}

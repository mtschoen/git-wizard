using GitWizard;
using GitWizardTests.TestSupport;
using MFTLib.Index;

namespace GitWizardTests.Discovery;

// How drive statuses become inventory observations, and which statuses need a scan.
[TestFixture]
public class RepositoryDiscoveryCoordinatorAccumulatorTests
{
    [TestCase(true, 0u)]
    [TestCase(false, 1u)]
    public void IncompleteWalkStatusCannotPublishEmptyInventory(bool exhausted, uint deniedSubtrees)
    {
        using var files = new PackedIndexFixture();
        var request = new DiscoveryRequest(new GitWizardConfiguration(), DiscoveryPurpose.Ordinary, false, false, []);
        var scope = DiscoveryScope.CreateExpanded(request, [files.TreePath], [], []);
        var block = MFTLibTestExtensions.SyntheticNotifications.CreateRootBlockStatus(
            BlockOrigin.ProducedByScan, 1, exhausted, PackedIndexFixture.CompletionTimestamp) with
        { AccessDeniedSubtreeCount = deniedSubtrees };
        var status = MFTLibTestExtensions.SyntheticNotifications.CreateRootStatus(RootKey.FromDirectory(files.TreePath),
            RootState.Ready, block, null) with
        { Producer = ProducerKind.Enumeration };
        var accumulator = new DiscoveryAccumulator(scope, new List<string>());
        accumulator.RecordDriveStatuses([new MftRootStatus(files.TreePath, status)]);
        accumulator.AddIndexedObservations(false, DiscoverySource.Scan, null);

        var inventory = accumulator.BuildInventory(DiscoveryRoute.RecursiveOnly, []);

        Assert.That(inventory.CanPublishFullInventory, Is.False);
    }

    [TestCase(@"c:\", @"c:\repos\one")]
    [TestCase(@"D:\", @"D:\repos\one")]
    public void VolumeRootObservationMatchesStatusKeyedByRootKey(string indexRoot, string repository)
    {
        var request = new DiscoveryRequest(new GitWizardConfiguration(), DiscoveryPurpose.Ordinary, false, false, []);
        var scope = DiscoveryScope.CreateExpanded(request, [indexRoot], [], []);
        var driveKey = RootKeyProjection.ParseRootKeys([indexRoot]).Single().ToString();
        var accumulator = new DiscoveryAccumulator(scope, new List<string> { repository });

        accumulator.RecordDriveStatuses([ReadyStatus(driveKey, RootKeyProjection.ParseRootKeys([indexRoot]).Single())]);
        accumulator.AddIndexedObservations(false, DiscoverySource.Snapshot, null);
        var inventory = accumulator.BuildInventory(DiscoveryRoute.Indexed, []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inventory.Outcome, Is.EqualTo(DiscoveryOutcome.CompleteNonempty));
            Assert.That(inventory.Observations.Single().Complete, Is.True);
            Assert.That(inventory.Observations.Single().Root, Is.EqualTo(indexRoot));
        }
    }

    [Test]
    public void VolumeRootRescanAndFailureAreFoundByRootKey()
    {
        var request = new DiscoveryRequest(new GitWizardConfiguration(), DiscoveryPurpose.Ordinary, false, false, []);
        var scope = DiscoveryScope.CreateExpanded(request, [@"c:\", @"d:\"], [], []);
        var accumulator = new DiscoveryAccumulator(scope, new List<string>());
        var failed = ReadyStatus("D", RootKeyProjection.ParseRootKeys([@"d:\"]).Single()) with { IndexStatus = null };
        accumulator.RecordDriveStatuses([ReadyStatus("C", RootKeyProjection.ParseRootKeys([@"c:\"]).Single()), failed]);
        accumulator.RescannedDrives.Add("C");
        accumulator.AddIndexedObservations(false, DiscoverySource.Snapshot, null);

        var observations = accumulator.Observations;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(observations[0].Source, Is.EqualTo(DiscoverySource.Scan));
            Assert.That(observations[0].Complete, Is.True);
            Assert.That(observations[1].Complete, Is.False);
            Assert.That(observations[1].Error, Does.Contain("no index status"));
        }
    }

    [Test]
    public void CapacityExhaustedBlock_IsFailedWithAMessageThatNamesTheStoreFailureAndTheRescan()
    {
        using var files = new PackedIndexFixture();
        var request = new DiscoveryRequest(new GitWizardConfiguration(), DiscoveryPurpose.Ordinary, false, false, []);
        var scope = DiscoveryScope.CreateExpanded(request, [files.TreePath], [], []);
        var accumulator = new DiscoveryAccumulator(scope, new List<string>());
        accumulator.RecordDriveStatuses([CapacityStatus(RootKey.FromDirectory(files.TreePath), true)]);
        accumulator.AddIndexedObservations(false, DiscoverySource.Scan, null);

        var observation = accumulator.Observations.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(observation.Complete, Is.False);
            Assert.That(observation.Error, Does.Contain("could not store a journal change"));
            Assert.That(observation.Error, Does.Contain("needs a rescan"));
            Assert.That(observation.Error, Does.Not.Contain("ran out of capacity"));
        }
    }

    [TestCase(DiscoveryPurpose.Watch, true, true)]
    [TestCase(DiscoveryPurpose.Watch, false, false)]
    [TestCase(DiscoveryPurpose.Ordinary, true, false)]
    public void NeedsScan_RescansACapacityExhaustedBlockOnlyForAWatch(DiscoveryPurpose purpose, bool exhausted, bool expected)
    {
        using var files = new PackedIndexFixture();
        var status = CapacityStatus(RootKey.FromDirectory(files.TreePath), exhausted);

        Assert.That(RepositoryDiscoveryCoordinator.NeedsScan(purpose, status), Is.EqualTo(expected));
    }

    static MftRootStatus CapacityStatus(RootKey root, bool exhausted)
    {
        var block = MFTLibTestExtensions.SyntheticNotifications.CreateRootBlockStatus(
            BlockOrigin.ProducedByScan, 1, exhausted, PackedIndexFixture.CompletionTimestamp);
        var status = MFTLibTestExtensions.SyntheticNotifications.CreateRootStatus(root, RootState.Ready, block, null) with
        { Producer = ProducerKind.Mft };
        return new MftRootStatus(root.ToString(), status);
    }

    static MftRootStatus ReadyStatus(string drive, RootKey root)
    {
        var block = MFTLibTestExtensions.SyntheticNotifications.CreateRootBlockStatus(
            BlockOrigin.ProducedByScan, 1, false, PackedIndexFixture.CompletionTimestamp);
        var status = MFTLibTestExtensions.SyntheticNotifications.CreateRootStatus(root, RootState.Ready, block, null) with
        { Producer = ProducerKind.Mft };
        return new MftRootStatus(drive, status);
    }
}

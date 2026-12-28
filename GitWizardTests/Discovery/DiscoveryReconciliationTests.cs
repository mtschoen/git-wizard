using GitWizardTests.TestSupport;

namespace GitWizardTests.Discovery;

[TestFixture]
public class DiscoveryReconciliationTests
{
    [TestCase(DiscoveryOutcome.Partial)]
    [TestCase(DiscoveryOutcome.Unusable)]
    public void IncompleteInventoryCannotPublish(DiscoveryOutcome outcome)
    {
        var inventory = new DiscoveryInventory
        {
            Outcome = outcome,
            Route = DiscoveryRoute.Indexed,
            Paths = [],
            RequestedNtfsDrives = ["C", "D"],
            Observations = [],
            RootStatuses = [],
            Errors = new Dictionary<string, string> { ["D"] = "offline" },
            WatchExcludedRoots = []
        };
        Assert.That(inventory.CanPublishFullInventory, Is.False);
    }

    [TestCase(DiscoveryOutcome.CompleteEmpty)]
    [TestCase(DiscoveryOutcome.CompleteNonempty)]
    public void CompleteInventoryCanPublish(DiscoveryOutcome outcome)
    {
        var inventory = new DiscoveryInventory
        {
            Outcome = outcome,
            Route = DiscoveryRoute.Indexed,
            Paths = [],
            RequestedNtfsDrives = ["C"],
            Observations = [],
            RootStatuses = [],
            Errors = new Dictionary<string, string>(),
            WatchExcludedRoots = []
        };
        Assert.That(inventory.CanPublishFullInventory, Is.True);
    }

    [Test]
    public void PartialZeroRetainsFailedAndUnobservedScope()
    {
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.Partial,
            Route = DiscoveryRoute.Indexed,
            Paths = [],
            RequestedNtfsDrives = ["C", "D"],
            Observations = [new RootObservation(@"C:\repos", false, true, DiscoverySource.Replay, null, null),
             new RootObservation(@"D:\repos", false, false, DiscoverySource.Replay, null, "offline")],
            RootStatuses = [],
            Errors = new Dictionary<string, string> { ["D"] = "offline" },
            WatchExcludedRoots = []
        };
        var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths(
            [@"C:\repos\gone", @"D:\repos\keep", @"E:\outside\keep"], inventory);
        Assert.That(reconciled, Is.EquivalentTo([@"D:\repos\keep", @"E:\outside\keep"]));
    }

    [Test]
    public void CompleteEmptyClearsPreviousList()
    {
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.CompleteEmpty,
            Route = DiscoveryRoute.Indexed,
            Paths = [],
            RequestedNtfsDrives = ["C"],
            Observations = [new RootObservation(@"C:\repos", false, true, DiscoverySource.Scan, FixedTime.Utc, null)],
            RootStatuses = [],
            Errors = new Dictionary<string, string>(),
            WatchExcludedRoots = []
        };
        var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths(
            [@"C:\repos\old1", @"C:\repos\old2"], inventory);
        Assert.That(reconciled, Is.Empty);
    }

    [Test]
    public void CompleteNonemptyReplacesPreviousList()
    {
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.CompleteNonempty,
            Route = DiscoveryRoute.Indexed,
            Paths = [@"C:\repos\new1", @"C:\repos\new2"],
            RequestedNtfsDrives = ["C"],
            Observations = [new RootObservation(@"C:\repos", false, true, DiscoverySource.Scan, FixedTime.Utc, null)],
            RootStatuses = [],
            Errors = new Dictionary<string, string>(),
            WatchExcludedRoots = []
        };
        var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths(
            [@"C:\repos\old1"], inventory);
        Assert.That(reconciled, Is.EquivalentTo([@"C:\repos\new1", @"C:\repos\new2"]));
    }

    [Test]
    public void UnusablePreservesPreviousListExactly()
    {
        string[] previous = [@"C:\repos\r1", @"D:\repos\r2"];
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.Unusable,
            Route = DiscoveryRoute.Indexed,
            Paths = [],
            RequestedNtfsDrives = ["C", "D"],
            Observations = [new RootObservation(@"C:\repos", false, false, DiscoverySource.Scan, null, "broker error"),
             new RootObservation(@"D:\repos", false, false, DiscoverySource.Scan, null, "offline")],
            RootStatuses = [],
            Errors = new Dictionary<string, string> { ["C"] = "broker error", ["D"] = "offline" },
            WatchExcludedRoots = []
        };
        var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths(previous, inventory);
        Assert.That(reconciled, Is.EquivalentTo(previous));
    }

    [Test]
    public void OverlappingRoots_FailedChildOverridesSuccessfulAncestor()
    {
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.Partial,
            Route = DiscoveryRoute.Indexed,
            Paths = [@"C:\repos\survived"],
            RequestedNtfsDrives = ["C"],
            Observations = [new RootObservation(@"C:\repos", false, true, DiscoverySource.Scan, FixedTime.Utc, null),
             new RootObservation(@"C:\repos\sub", false, false, DiscoverySource.Scan, null, "access denied")],
            RootStatuses = [],
            Errors = new Dictionary<string, string> { [@"C:\repos\sub"] = "access denied" },
            WatchExcludedRoots = []
        };
        var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths(
            [@"C:\repos\gone", @"C:\repos\sub\child_keep", @"C:\repos\survived"], inventory);
        Assert.That(reconciled, Is.EquivalentTo([@"C:\repos\sub\child_keep", @"C:\repos\survived"]));
    }

    [Test]
    public void OverlappingRoots_SuccessfulChildOverridesFailedAncestor()
    {
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.Partial,
            Route = DiscoveryRoute.Indexed,
            Paths = [],
            RequestedNtfsDrives = ["C"],
            Observations = [new RootObservation(@"C:\repos", false, false, DiscoverySource.Scan, null, "access denied"),
             new RootObservation(@"C:\repos\sub", false, true, DiscoverySource.Scan, FixedTime.Utc, null)],
            RootStatuses = [],
            Errors = new Dictionary<string, string> { [@"C:\repos"] = "access denied" },
            WatchExcludedRoots = []
        };
        var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths(
            [@"C:\repos\sub\gone", @"C:\repos\keep"], inventory);
        Assert.That(reconciled, Is.EquivalentTo([@"C:\repos\keep"]));
    }

    [Test]
    public void StaleSnapshotDoesNotPruneMissingEntries()
    {
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.CompleteNonempty,
            Route = DiscoveryRoute.Indexed,
            Paths = [@"C:\repos\found"],
            RequestedNtfsDrives = ["C"],
            Observations = [new RootObservation(@"C:\repos", false, true, DiscoverySource.Snapshot, FixedTime.Utc.AddHours(-2), null)],
            RootStatuses = [],
            Errors = new Dictionary<string, string>(),
            WatchExcludedRoots = []
        };
        var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths(
            [@"C:\repos\old", @"C:\repos\found"], inventory);
        Assert.That(reconciled, Is.EquivalentTo([@"C:\repos\old", @"C:\repos\found"]));
    }

    [Test]
    public void ExactRetainedRoots_ReconcileByPathIdentityAndObservationPrecedence()
    {
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.Partial,
            Route = DiscoveryRoute.Indexed,
            Paths = [],
            RequestedNtfsDrives = ["C"],
            Observations =
            [
                new(@"C:\repos", false, true, DiscoverySource.Scan, null, null),
                new(@"E:\retained", false, false, DiscoverySource.Scan, null, "offline"),
                new(@"e:\retained\gone\", true, true, DiscoverySource.Scan, null, null),
                new(@"E:\retained\tie", true, true, DiscoverySource.Scan, null, null),
                new(@"E:\retained\tie", true, false, DiscoverySource.Scan, null, "offline"),
                new("e:/retained/TIE", true, true, DiscoverySource.Scan, null, null),
                new(@"E:\retained\snapshot", true, true, DiscoverySource.Snapshot, null, null),
                new(@"E:\retained", true, true, DiscoverySource.Scan, null, null),
                new("/other/Repo", true, true, DiscoverySource.Recursive, null, null)
            ],
            RootStatuses = [],
            Errors = new Dictionary<string, string> { ["E"] = "offline" },
            WatchExcludedRoots = []
        };
        var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths(
            [@"C:\repos\gone", "E:/retained/GONE", "E:/retained/tie", "E:/retained/snapshot",
             "E:/retained", "E:/retained/gone/nested", "/other/repo", "/other/Repo"], inventory);
        Assert.That(reconciled, Is.EqualTo(
            ["E:/retained/tie", "E:/retained/snapshot", "E:/retained", "E:/retained/gone/nested", "/other/repo"]));
    }

    [Test]
    public void PosixCaseDistinctions_PreservedInReconciliation()
    {
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.CompleteNonempty,
            Route = DiscoveryRoute.RecursiveOnly,
            Paths = ["/repos/MyRepo"],
            RequestedNtfsDrives = [],
            Observations = [new RootObservation("/repos", false, true, DiscoverySource.Recursive, FixedTime.Utc, null)],
            RootStatuses = [],
            Errors = new Dictionary<string, string>(),
            WatchExcludedRoots = []
        };
        var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths(
            ["/repos/myrepo"], inventory);
        Assert.That(reconciled, Is.EquivalentTo(["/repos/MyRepo"]));
    }

    [Test]
    public void PartialReconciliation_PaddedSavedPathWithCompleteTrimmedExactRoot_DoesNotDuplicateLine()
    {
        using var directory = OperatingSystem.IsWindows() ? new TempDirectory() : null;
        var ordinaryRepo = directory is null ? @"D:\other\repo" : Path.Combine(directory.Path, "repo");
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.Partial,
            Route = DiscoveryRoute.Indexed,
            Paths = [ordinaryRepo],
            RequestedNtfsDrives = [ordinaryRepo[..1]],
            Observations =
            [
                new RootObservation(ordinaryRepo, true, true, DiscoverySource.Scan, FixedTime.Utc, null),
                new RootObservation(@"C:\tree\work.", false, false, DiscoverySource.Scan, null,
                    CandidateAdmissionPolicy.TrailingPeriodReason)
            ],
            RootStatuses = [],
            Errors = new Dictionary<string, string>
            {
                [@"C:\tree\work."] = CandidateAdmissionPolicy.TrailingPeriodReason
            },
            WatchExcludedRoots = []
        };

        var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths([ordinaryRepo + " "], inventory);
        Assert.That(reconciled, Is.EqualTo([ordinaryRepo]));
    }

    [Test]
    public void PartialReconciliation_LiteralSkipAndCompleteOrdinarySibling_RetainsBoth()
    {
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.Partial,
            Route = DiscoveryRoute.Indexed,
            Paths = [@"D:\other\repo"],
            RequestedNtfsDrives = ["D"],
            Observations =
            [
                new RootObservation(@"D:\other\repo ", true, false, DiscoverySource.Scan, null,
                    CandidateAdmissionPolicy.TrailingSpaceReason),
                new RootObservation(@"D:\other\repo", true, true, DiscoverySource.Scan, FixedTime.Utc, null)
            ],
            RootStatuses = [],
            Errors = new Dictionary<string, string>
            {
                [@"D:\other\repo "] = CandidateAdmissionPolicy.TrailingSpaceReason
            },
            WatchExcludedRoots = []
        };

        var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths(
            [@"D:\other\repo ", @"D:\other\repo"], inventory);
        Assert.That(reconciled, Is.EquivalentTo([@"D:\other\repo ", @"D:\other\repo"]));
    }

    [Test]
    public void PartialReconciliation_PaddedSavedPathWithIncompleteTrimmedExactRoot_RetainsSavedPath()
    {
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.Partial,
            Route = DiscoveryRoute.Indexed,
            Paths = [],
            RequestedNtfsDrives = ["D"],
            Observations =
            [
                new RootObservation(@"D:\other\repo", true, false, DiscoverySource.Scan, null, "offline"),
                new RootObservation(@"C:\repos", false, true, DiscoverySource.Scan, FixedTime.Utc, null)
            ],
            RootStatuses = [],
            Errors = new Dictionary<string, string> { [@"D:\other\repo"] = "offline" },
            WatchExcludedRoots = []
        };

        var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths([@"D:\other\repo "], inventory);
        Assert.That(reconciled, Is.EqualTo([@"D:\other\repo "]));
    }

    [Test, Platform("Win")]
    [Category("OsSpecific")]
    public void PartialReconciliation_ExistingLiteralDirectoryWithCompleteOrdinarySibling_RetainsBoth()
    {
        using var directory = new TempDirectory();
        var ordinaryRepo = Path.Combine(directory.Path, "leaf");
        var literalFolder = ordinaryRepo + " ";
        var extendedLiteral = @"\\?\" + literalFolder;
        try
        {
            Directory.CreateDirectory(ordinaryRepo);
            Directory.CreateDirectory(extendedLiteral);
            var inventory = new DiscoveryInventory
            {
                Outcome = DiscoveryOutcome.Partial,
                Route = DiscoveryRoute.Indexed,
                Paths = [ordinaryRepo],
                RequestedNtfsDrives = ["C"],
                Observations =
                [
                    new RootObservation(ordinaryRepo, true, true, DiscoverySource.Scan, FixedTime.Utc, null),
                    new RootObservation(@"C:\tree\work.", false, false, DiscoverySource.Scan, null,
                        CandidateAdmissionPolicy.TrailingPeriodReason)
                ],
                RootStatuses = [],
                Errors = new Dictionary<string, string>
                {
                    [@"C:\tree\work."] = CandidateAdmissionPolicy.TrailingPeriodReason
                },
                WatchExcludedRoots = []
            };

            var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths([literalFolder, ordinaryRepo], inventory);
            Assert.That(reconciled, Is.EquivalentTo([literalFolder, ordinaryRepo]).IgnoreCase);
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(extendedLiteral);
        }
    }

    [Test]
    public async Task ResultDisposal_ClosesSession_WhenNotDetached()
    {
        await using var fixture = new IndexOwnerFixture();
        await fixture.StartAsync();
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.CompleteNonempty,
            Route = DiscoveryRoute.Indexed,
            Paths = ["C:\\repo"],
            RequestedNtfsDrives = ["C"],
            Observations = [],
            RootStatuses = [],
            Errors = new Dictionary<string, string>(),
            WatchExcludedRoots = []
        };
        var result = new RepositoryDiscoveryResult(inventory, fixture.Owner);
        await result.DisposeAsync();
        Assert.That(fixture.ConnectionDisposals, Is.EqualTo(1));
    }

    [Test]
    public async Task ResultDetach_SurvivesResultDisposal()
    {
        await using var fixture = new IndexOwnerFixture();
        await fixture.StartAsync();
        var inventory = new DiscoveryInventory
        {
            Outcome = DiscoveryOutcome.CompleteNonempty,
            Route = DiscoveryRoute.Indexed,
            Paths = ["C:\\repo"],
            RequestedNtfsDrives = ["C"],
            Observations = [],
            RootStatuses = [],
            Errors = new Dictionary<string, string>(),
            WatchExcludedRoots = []
        };
        var result = new RepositoryDiscoveryResult(inventory, fixture.Owner);
        var detached = result.DetachIndexSession();
        Assert.That(detached, Is.SameAs(fixture.Owner));
        await result.DisposeAsync();
        Assert.That(fixture.ConnectionDisposals, Is.Zero);
    }
}

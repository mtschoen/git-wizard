using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests.Discovery;

[TestFixture]
[Platform("Win")]
[Category("OsSpecific")]
public class DiscoveryReconciliationLiteralPathTests
{
    [Test]
    public void CompleteNonempty_ExistingLiteralOutsideSearchRoots_RetainsBoth()
    {
        using var directory = new TempDirectory();
        var searchRoot = Path.Combine(directory.Path, "search");
        var ordinaryLeaf = Path.Combine(directory.Path, "other", "leaf");
        var literalLeaf = ordinaryLeaf + " ";
        var extendedLiteral = Literal(literalLeaf);
        try
        {
            Directory.CreateDirectory(searchRoot);
            Directory.CreateDirectory(ordinaryLeaf);
            Directory.CreateDirectory(extendedLiteral);
            var inventory = CreateCompleteInventory(DiscoveryOutcome.CompleteNonempty, [ordinaryLeaf],
                [new RootObservation(searchRoot, false, true, DiscoverySource.Scan, FixedTime.Utc, null),
                 new RootObservation(ordinaryLeaf, true, true, DiscoverySource.Scan, FixedTime.Utc, null)]);

            var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths([literalLeaf, ordinaryLeaf], inventory);
            Assert.That(reconciled, Is.EquivalentTo([literalLeaf, ordinaryLeaf]).IgnoreCase);
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(extendedLiteral);
        }
    }

    [Test]
    public void CompleteNonempty_PaddedSavedPathWithoutLiteralDirectory_ReturnsSingleOrdinaryEntry()
    {
        using var directory = new TempDirectory();
        var searchRoot = Path.Combine(directory.Path, "search");
        var ordinaryLeaf = Path.Combine(directory.Path, "other", "leaf");
        Directory.CreateDirectory(searchRoot);
        Directory.CreateDirectory(ordinaryLeaf);
        var inventory = CreateCompleteInventory(DiscoveryOutcome.CompleteNonempty, [ordinaryLeaf],
            [new RootObservation(searchRoot, false, true, DiscoverySource.Scan, FixedTime.Utc, null),
             new RootObservation(ordinaryLeaf, true, true, DiscoverySource.Scan, FixedTime.Utc, null)]);

        var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths([ordinaryLeaf + " "], inventory);
        Assert.That(reconciled, Is.EqualTo([ordinaryLeaf]).IgnoreCase);
    }

    [Test]
    public void CompleteEmpty_ExistingLiteralNonRepoInsideObservedSearchRoot_ReturnsEmpty()
    {
        using var directory = new TempDirectory();
        var searchRoot = Path.Combine(directory.Path, "search");
        var literalLeaf = Path.Combine(searchRoot, "leaf ");
        var extendedLiteral = Literal(literalLeaf);
        try
        {
            Directory.CreateDirectory(searchRoot);
            Directory.CreateDirectory(extendedLiteral);
            var inventory = CreateCompleteInventory(DiscoveryOutcome.CompleteEmpty, [],
                [new RootObservation(searchRoot, false, true, DiscoverySource.Scan, FixedTime.Utc, null)]);

            var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths([literalLeaf], inventory);
            Assert.That(reconciled, Is.Empty);
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(extendedLiteral);
        }
    }

    [Test]
    public void CompleteEmpty_ExistingLiteralOutsideSearchRoots_RetainsLiteralPath()
    {
        using var directory = new TempDirectory();
        var searchRoot = Path.Combine(directory.Path, "search");
        var literalLeaf = Path.Combine(directory.Path, "other", "leaf ");
        var extendedLiteral = Literal(literalLeaf);
        try
        {
            Directory.CreateDirectory(searchRoot);
            Directory.CreateDirectory(extendedLiteral);
            var inventory = CreateCompleteInventory(DiscoveryOutcome.CompleteEmpty, [],
                [new RootObservation(searchRoot, false, true, DiscoverySource.Scan, FixedTime.Utc, null)]);

            var reconciled = RepositoryDiscoveryCoordinator.ReconcilePaths([literalLeaf], inventory);
            Assert.That(reconciled, Is.EqualTo([literalLeaf]).IgnoreCase);
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(extendedLiteral);
        }
    }

    [TestCase(true, DiscoveryOutcome.CompleteNonempty, TestName = "DiscoverAsync_AllowRepositoryList_LiteralAndOrdinary_SkipsLiteral")]
    [TestCase(false, DiscoveryOutcome.CompleteEmpty, TestName = "DiscoverAsync_AllowRepositoryList_LiteralOnly_ReturnsCompleteEmpty")]
    public async Task DiscoverAsync_AllowRepositoryList_WithExistingLiteralDirectory_AvoidsDiscovery(
        bool includeOrdinary, DiscoveryOutcome expectedOutcome)
    {
        using var directory = new TempDirectory();
        var searchRoot = Path.Combine(directory.Path, "search");
        var ordinaryLeaf = Path.Combine(directory.Path, "other", "leaf");
        var literalLeaf = ordinaryLeaf + " ";
        var extendedLiteral = Literal(literalLeaf);
        try
        {
            Directory.CreateDirectory(searchRoot);
            Directory.CreateDirectory(ordinaryLeaf);
            Directory.CreateDirectory(extendedLiteral);
            string[] saved = includeOrdinary ? [literalLeaf, ordinaryLeaf] : [literalLeaf];
            var openCalls = 0;
            var crawlCalls = 0;
            var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
            {
                IsWindows = true,
                IsLinux = false,
                CrawlRootAsync = (_, _, _) =>
                {
                    crawlCalls++;
                    throw new AssertionException("Cached list reuse must not crawl.");
                },
                OpenIndexAsync = (_, _, _, _) =>
                {
                    openCalls++;
                    throw new AssertionException("Cached list reuse must not open an index.");
                },
                ReadListAsync = _ => Task.FromResult<string[]?>(saved),
                WriteListAsync = (_, _) => throw new AssertionException("Cached list reuse must not rewrite the list."),
                CandidateExists = RepositoryCandidateProbe.Exists,
                CreateLinuxSource = () => throw new PlatformNotSupportedException()
            });
            var configuration = new GitWizardConfiguration
            {
                SearchPaths = [searchRoot],
                IncludeTempDirectories = true
            };

            await using var result = await coordinator.DiscoverAsync(
                new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, true, false, []),
                null,
                TestContext.CurrentContext.CancellationToken);

            string[] expectedPaths = includeOrdinary ? [ordinaryLeaf] : [];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Inventory.Outcome, Is.EqualTo(expectedOutcome));
                Assert.That(result.Inventory.CanPublishFullInventory, Is.True);
                Assert.That(result.Inventory.Paths, Is.EqualTo(expectedPaths).IgnoreCase);
                Assert.That(openCalls, Is.Zero);
                Assert.That(crawlCalls, Is.Zero);
            }
        }
        finally
        {
            TempDirectoryCleanup.DeleteOrReport(extendedLiteral);
        }
    }

    static DiscoveryInventory CreateCompleteInventory(
        DiscoveryOutcome outcome, string[] paths, RootObservation[] observations) =>
        new()
        {
            Outcome = outcome,
            Route = DiscoveryRoute.Indexed,
            Paths = paths,
            RequestedNtfsDrives = ["C"],
            Observations = observations,
            RootStatuses = [],
            Errors = new Dictionary<string, string>(),
            WatchExcludedRoots = []
        };

    static string Literal(string path) => @"\\?\" + path;
}

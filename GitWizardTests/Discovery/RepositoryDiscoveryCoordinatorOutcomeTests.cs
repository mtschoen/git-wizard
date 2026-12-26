using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests.Discovery;

// Partial, unusable and complete-empty outcomes, and what each writes to the repository list.
[TestFixture]
public class RepositoryDiscoveryCoordinatorOutcomeTests
{
    [Test]
    public async Task OneHealthyEmpty_OneFailed_IsPartialZero_RetainsFailedListEntries()
    {
        using var files = new PackedIndexFixture();

        var writtenPaths = new List<string[]>();
        var failedRoot = Path.Combine(files.DirectoryPath, "unavailable");
        var treePath = files.TreePath;
        var configuration = new GitWizardConfiguration { SearchPaths = { files.TreePath, failedRoot } };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Rebuild, false, false, []);

        var dependencies = new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS crawler invoked"),
            OpenIndexAsync = StatusSessions.Opener(files,
                ('C', SyntheticDriveBehavior.Ready), ('D', SyntheticDriveBehavior.Offline)),
            ReadListAsync = _ => Task.FromResult<string[]?>([Path.Combine(treePath, "gone"), Path.Combine(failedRoot, "keep")]),
            WriteListAsync = (paths, _) => { writtenPaths.Add([.. paths]); return Task.CompletedTask; },
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        };

        var coordinator = new RepositoryDiscoveryCoordinator(dependencies);
        var scope = DiscoveryScope.CreateExpanded(request, (string[])[.. configuration.SearchPaths],
            request.RetainedRoots, []);
        await using var result = await coordinator.DiscoverScopeAsync(request, scope, null, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Partial));
            Assert.That(result.Inventory.Paths, Is.Empty);
            Assert.That(writtenPaths.Single(), Is.EquivalentTo([Path.Combine(failedRoot, "keep")]).IgnoreCase);
        }
    }

    [Test, Platform("Win")]
    [Category("OsSpecific")]
    public async Task EveryDriveFailed_IsUnusable_ListWriterNeverCalled()
    {
        using var files = new PackedIndexFixture();

        var listWriterCalled = false;
        var configuration = new GitWizardConfiguration { SearchPaths = { @"C:\repos" } };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, false, []);

        var dependencies = new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS crawler invoked"),
            OpenIndexAsync = StatusSessions.Opener(files, ('C', SyntheticDriveBehavior.Offline)),
            ReadListAsync = _ => Task.FromResult<string[]?>([@"C:\repos\keep"]),
            WriteListAsync = (_, _) => { listWriterCalled = true; return Task.CompletedTask; },
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        };

        var coordinator = new RepositoryDiscoveryCoordinator(dependencies);
        var scope = DiscoveryScope.CreateExpanded(request, (string[])[.. configuration.SearchPaths],
            request.RetainedRoots, []);
        await using var result = await coordinator.DiscoverScopeAsync(request, scope, null, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Unusable));
            Assert.That(listWriterCalled, Is.False);
        }
    }

    [Test]
    public async Task FreshGloballyEmpty_IsCompleteEmpty_ListWriterCalledWithEmptyArray()
    {
        using var files = new PackedIndexFixture();

        var writtenPaths = new List<string[]>();
        var configuration = new GitWizardConfiguration { SearchPaths = { files.TreePath } };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Rebuild, false, false, []);

        var dependencies = new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS crawler invoked"),
            OpenIndexAsync = StatusSessions.Opener(files, ('X', SyntheticDriveBehavior.Ready)),
            ReadListAsync = _ => Task.FromResult<string[]?>([@"C:\repos\old"]),
            WriteListAsync = (paths, _) => { writtenPaths.Add([.. paths]); return Task.CompletedTask; },
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        };

        var coordinator = new RepositoryDiscoveryCoordinator(dependencies);
        await using var result = await coordinator.DiscoverAsync(request, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.CompleteEmpty));
            Assert.That(writtenPaths.Single(), Is.Empty);
        }
    }

    [Test]
    public async Task RescanPreservesOldReadyBlockPlusProducerError_IsUnusable_NeverCurrentSuccess()
    {
        using var files = new PackedIndexFixture();

        var configuration = new GitWizardConfiguration { SearchPaths = { files.TreePath } };
        var request = new DiscoveryRequest(configuration, DiscoveryPurpose.Rebuild, false, false, []);

        var dependencies = new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("NTFS crawler invoked"),
            OpenIndexAsync = StatusSessions.OpenerFailingRescan(files, "MFT producer failed during rescan",
                ('X', SyntheticDriveBehavior.Ready)),
            ReadListAsync = _ => Task.FromResult<string[]?>(null),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        };

        var coordinator = new RepositoryDiscoveryCoordinator(dependencies);
        await using var result = await coordinator.DiscoverAsync(request, null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Unusable));
            Assert.That(result.Inventory.CanPublishFullInventory, Is.False);
            Assert.That(result.Inventory.Errors, Does.ContainKey(SearchPaths.ResolveOnDiskPath(files.TreePath)).WithValue("MFT producer failed during rescan"));
        }
    }
}

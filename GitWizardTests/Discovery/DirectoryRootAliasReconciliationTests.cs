using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.Discovery;

/// <summary>
/// A configured alias root publishes repositories in resolved coordinates, so a partial discovery must
/// reconcile the saved list against the resolved coverage: a stale entry under the resolved root is
/// pruned, while entries under the failed root survive.
/// </summary>
[TestFixture]
public class DirectoryRootAliasReconciliationTests
{
    // The crawl case takes the walk route a non-Windows host uses, on every host.
    [TestCase(false)]
    [TestCase(true)]
    public async Task Rebuild_PartialAliasDiscovery_PrunesResolvedStaleEntryAndKeepsFailedRootEntry(bool crawl)
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var alias = Path.Combine(files.DirectoryPath, "alias");
        Directory.CreateSymbolicLink(alias, files.TreePath);
        var missingRoot = Path.Combine(files.DirectoryPath, "missing");
        var stale = Path.Combine(files.TreePath, "gone");
        var failedRootEntry = Path.Combine(missingRoot, "kept");
        var listWrites = new List<IReadOnlyList<string>>();
        var source = SyntheticIndexSource.Create(files.Producer);
        var configureOptions = files.ConfigureOptions;
        var defaults = RepositoryDiscoveryDependencies.CreateDefault(options =>
            configureOptions(options) with { CacheMode = CacheMode.Disabled, MftSource = source });
        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = defaults.IsWindows && !crawl,
            IsLinux = defaults.IsLinux,
            CrawlRootAsync = defaults.CrawlRootAsync,
            ConfigureOptions = defaults.ConfigureOptions,
            ReadListAsync = _ => Task.FromResult<string[]?>([stale, failedRootEntry]),
            WriteListAsync = (paths, _) => { listWrites.Add(paths); return Task.CompletedTask; },
            CandidateExists = defaults.CandidateExists,
            CreateLinuxSource = defaults.CreateLinuxSource
        });
        var configuration = new GitWizardConfiguration
        {
            SearchPaths = [alias, missingRoot],
            IncludeTempDirectories = true
        };

        await using var result = await coordinator.DiscoverAsync(
            new DiscoveryRequest(configuration, DiscoveryPurpose.Rebuild, false, false, []), null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Partial));
            Assert.That(listWrites.Single(), Is.EquivalentTo([Path.Combine(files.TreePath, "repo"), failedRootEntry]));
        }
    }

    [TestCase(false)]
    [TestCase(true, Description = "Issue 484: exclude the failed root before the startup catch-up snapshot.")]
    public async Task WatchStartup_PartialAliasDiscovery_PrunesResolvedStaleEntryAndKeepsFailedRootEntry(bool holdHealthyStart)
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var alias = Path.Combine(files.DirectoryPath, "alias");
        Directory.CreateSymbolicLink(alias, files.TreePath);
        var failedRoot = Directory.CreateDirectory(Path.Combine(files.DirectoryPath, "Y")).FullName;
        var stale = Path.Combine(files.TreePath, "gone");
        var failedRootEntry = Path.Combine(failedRoot, "kept");
        using var cancellation = new CancellationTokenSource();
        var cancellationToken = cancellation.Token;
        var failedRootExcluded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scripted = new ScriptedWatchSource
        {
            StartFailure = volume =>
            {
                if (holdHealthyStart && volume == 'X')
                {
                    failedRootExcluded.Task.WaitAsync(cancellationToken).GetAwaiter().GetResult();
                }
                return null;
            }
        };
        var progress = new SynchronousProgress<WatchStartupProgress>(update =>
        {
            if (update.Readiness?.TryGet("Y", out var status) == true && status.State == VolumeWatchState.Excluded)
            {
                failedRootExcluded.TrySetResult();
            }
        });
        var expandedAlias = PathAdmission.Evaluate(alias, PathAdmissionContext.SearchRoot).AdmittedPath!;
        var expandedFailedRoot = PathAdmission.Evaluate(failedRoot, PathAdmissionContext.SearchRoot).AdmittedPath!;
        // Production keys each index by the expanded configured root: Windows keeps the alias (the index
        // reports the resolved directory itself), while a non-Windows host resolves the link first.
        var indices = await Task.WhenAll(
            files.OpenMftIndexAsync(scripted, 'X', RootKey.FromDirectory(expandedAlias)),
            files.OpenMftIndexAsync(scripted, 'Y', RootKey.FromDirectory(expandedFailedRoot)));
        Assert.That(IndexRootPath.Read(indices[0], cancellationToken), Is.EqualTo(files.TreePath));
        var session = new MftIndexSession(indices, null, [expandedAlias, expandedFailedRoot], new Dictionary<string, string>());
        var listWrites = new List<IReadOnlyList<string>>();
        var coordinator = new RepositoryDiscoveryCoordinator(new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("Indexed roots must not be crawled."),
            OpenIndexAsync = (_, _, _, _) => Task.FromResult(session),
            ReadListAsync = _ => Task.FromResult<string[]?>([stale, failedRootEntry]),
            WriteListAsync = (paths, _) => { listWrites.Add(paths); return Task.CompletedTask; },
            CandidateExists = (_, _) => true,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        });
        var configuration = new GitWizardConfiguration { SearchPaths = { alias, failedRoot }, IncludeTempDirectories = true };
        var startupTask = coordinator.PrepareWatchAsync(
            new DiscoveryRequest(configuration, DiscoveryPurpose.Watch, false, false, []), null, progress, cancellation.Token);
        await scripted.WaitForStartAsync('Y', 1, cancellation.Token);
        scripted.WatchFor('Y').LoseChannel(new IOException("Y journal corrupt"));
        await scripted.WaitForStartAsync('X', 1, cancellation.Token);
        await scripted.WatchFor('X').PublishCaughtUpAsync(TestContext.CurrentContext.CancellationToken);
        await using var startup = await startupTask;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.Partial));
            Assert.That(listWrites.Single(), Is.EquivalentTo([Path.Combine(files.TreePath, "repo"), failedRootEntry]));
        }
    }
}

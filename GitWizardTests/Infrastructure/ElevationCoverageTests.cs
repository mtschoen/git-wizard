using System.Runtime.Versioning;
using GitWizard;
using GitWizardTests.TestSupport;
using MFTLib;
using MFTLib.Index;

namespace GitWizardTests;

/// <summary>
/// <para>
/// Exercises the real-privilege discovery path that fake-injected <see cref="ElevationDecisionTests"/>
/// deliberately cannot reach, alongside real broker-fallback paths through
/// <see cref="RepositoryDiscoveryCoordinator"/> and <c>MftIndexSession.OpenSelectedVolumesAsync</c>.
/// </para>
/// <para>
/// <see cref="DiscoverAsync_Elevated_FindsPreExistingRepository"/> carries <c>[Category("RequiresAdmin")]</c>
/// and runs only when the test process is genuinely elevated. A normal non-elevated <c>dotnet test</c>
/// short-circuits that test to Inconclusive (no UAC, no failure); <c>scripts/run-coverage.ps1</c>
/// self-elevates to include it in the coverage truth. Mirrors MFTLib's RequiresAdmin pattern.
/// The two fake-launcher fallback tests exercise MFTLib's <see cref="ProducerSelection.Automatic"/>
/// persistent-open walk fallback through <c>MftIndexSession.OpenSelectedVolumesAsync</c> over
/// <see cref="PackedIndexFixture"/> and run without elevation on Windows.
/// </para>
/// <para>
/// IMPORTANT: the elevation guard MUST be the first statement of the elevated test *body*, not in [SetUp].
/// NUnit does NOT reliably skip the test body when SetUp calls Assert.Inconclusive, so a SetUp-only guard
/// lets the body run against the real provider and fire UAC.
/// </para>
/// <para>
/// Windows-only (MFT is NTFS-specific), so it contributes nothing to the Linux CI coverage gate -
/// that gate is the cheap cross-platform regression floor; the real-privilege truth comes from the
/// elevated Windows run.
/// </para>
/// </summary>
[Platform("Win")]
[Category("OsSpecific")]
[SupportedOSPlatform("windows")]
[NonParallelizable]
public class ElevationCoverageTests
{
    LocalFilesSandbox? _sandbox;

    [SetUp]
    public void SetUp()
    {
        // Safe even when we'll go Inconclusive: this only makes a temp dir, no elevation call.
        _sandbox = new LocalFilesSandbox();
    }

    [TearDown]
    public void TearDown() => _sandbox?.Dispose();

    [Test]
    [Category("RequiresAdmin")]
    public async Task DiscoverAsync_Elevated_FindsPreExistingRepository()
    {
        // Guard FIRST, in the body (NUnit does not reliably skip the body from a SetUp guard).
        if (!ElevationUtilities.DefaultProvider.IsElevated()) { Assert.Inconclusive("Requires admin"); return; }

        using var rootDir = new TempDirectory("GitWizardMftScan-");
        var searchRoot = rootDir.Path;
        var repositoryPath = Path.Combine(searchRoot, "repo");
        Directory.CreateDirectory(Path.Combine(repositoryPath, ".git"));

        var configuration = new GitWizardConfiguration { SearchPaths = { searchRoot } };
        var dependencies = new RepositoryDiscoveryDependencies
        {
            IsWindows = true,
            IsLinux = false,
            CrawlRootAsync = (_, _, _) => throw new AssertionException("Windows discovery uses the index session."),
            OpenIndexAsync = (drives, cacheMode, progress, token) => MftIndexSession.OpenSelectedVolumesAsync(
                drives,
                new BrokerSession(UiBrokerLauncher.LaunchUiBroker),
                new MftIndexSession.CacheSelection(
                    MftIndexCachePolicy.GetCacheDirectory(LocalFiles.GetLocalFilesPath()),
                    cacheMode),
                progress,
                token,
                options => EnumerationDiscovery.ConfigureWalk(options, configuration)),
            ReadListAsync = _ => Task.FromResult<string[]?>(null),
            WriteListAsync = (_, _) => Task.CompletedTask,
            CandidateExists = RepositoryCandidateProbe.Exists,
            CreateLinuxSource = () => throw new PlatformNotSupportedException()
        };

        await using var result = await new RepositoryDiscoveryCoordinator(dependencies).DiscoverAsync(
            new DiscoveryRequest(configuration, DiscoveryPurpose.Ordinary, false, false, []),
            null, CancellationToken.None);

        var connectionFailure = result.Inventory.Errors.Values.FirstOrDefault(TestUtilities.IsBrokerConnectionFailure);
        if (connectionFailure is not null)
        {
            Assert.Fail($"The UI app-host broker never connected: {connectionFailure}");
            return;
        }

        if (result.Inventory.Errors.Count > 0)
        {
            Assert.Fail($"MFT scan failed: {string.Join("; ", result.Inventory.Errors.Values)}");
            return;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Inventory.Outcome, Is.EqualTo(DiscoveryOutcome.CompleteNonempty),
                "The UI broker host connected, but the existing repository was not discovered.");
            Assert.That(result.Inventory.Paths, Does.Contain(repositoryPath).IgnoreCase);
        }
    }

    [Test]
    public async Task OpenSelectedVolumesAsync_DeclinedBroker_WalksOwnedRoot()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var expectedRepositoryPath = Path.Combine(files.TreePath, "repo");
        var receivedBrokerArguments = new List<string>();
        var configuration = new GitWizardConfiguration { SearchPaths = { files.TreePath }, IncludeTempDirectories = true };

        await using var session = await MftIndexSession.OpenSelectedVolumesAsync(
            [files.TreePath],
            new BrokerSession(brokerArguments =>
            {
                receivedBrokerArguments.Add(brokerArguments);
                return false;
            }),
            MftIndexCachePolicy.GetCacheDirectory(LocalFiles.GetLocalFilesPath()),
            null,
            CancellationToken.None,
            options => files.ConfigureOptions(EnumerationDiscovery.ConfigureWalk(options, configuration)));

        var status = session.CaptureRootStatuses().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receivedBrokerArguments, Has.Count.EqualTo(1));
            Assert.That(session.ScanErrors, Is.Empty);
            Assert.That(status.IndexStatus!.Producer, Is.EqualTo(ProducerKind.Enumeration));
            Assert.That(status.IndexStatus!.MftUnavailable, Is.EqualTo(MftUnavailableReason.ElevationDeclined));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receivedBrokerArguments.Single(), Does.StartWith("--broker --pipe "));
            Assert.That(session.IndexSet.Search(new SearchQuery(".git", NameMatchMode.Exact)).Single().Parent!.Value.Path,
                Is.EqualTo(expectedRepositoryPath).IgnoreCase);
        }
    }

    [Test]
    public async Task OpenSelectedVolumesAsync_BrokerNeverConnects_WalksOwnedRoot()
    {
        using var files = new PackedIndexFixture();
        files.AddMarker("repo");
        var expectedRepositoryPath = Path.Combine(files.TreePath, "repo");
        var receivedBrokerArguments = new List<string>();
        var configuration = new GitWizardConfiguration { SearchPaths = { files.TreePath }, IncludeTempDirectories = true };

        await using var session = await MftIndexSession.OpenSelectedVolumesAsync(
            [files.TreePath],
            new BrokerSession(brokerArguments =>
            {
                receivedBrokerArguments.Add(brokerArguments);
                return true;
            }, TimeSpan.FromMilliseconds(50)),
            MftIndexCachePolicy.GetCacheDirectory(LocalFiles.GetLocalFilesPath()),
            null,
            CancellationToken.None,
            options => files.ConfigureOptions(EnumerationDiscovery.ConfigureWalk(options, configuration)));

        var status = session.CaptureRootStatuses().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receivedBrokerArguments, Has.Count.EqualTo(1));
            Assert.That(session.ScanErrors, Is.Empty);
            Assert.That(status.IndexStatus!.Producer, Is.EqualTo(ProducerKind.Enumeration));
            Assert.That(status.IndexStatus!.MftUnavailable, Is.EqualTo(MftUnavailableReason.BrokerUnavailable));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(receivedBrokerArguments.Single(), Does.StartWith("--broker --pipe "));
            Assert.That(session.IndexSet.Search(new SearchQuery(".git", NameMatchMode.Exact)).Single().Parent!.Value.Path,
                Is.EqualTo(expectedRepositoryPath).IgnoreCase);
        }
    }
}

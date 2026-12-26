using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests.Discovery;

/// <summary>How a report refresh consumes the sizes computed during discovery.</summary>
[TestFixture]
[Platform("Win")]
[Category("OsSpecific")]
[NonParallelizable]
public class RepositorySizeCalculatorReportTests : RepositorySizeCalculatorFixture
{
    [Test, NonParallelizable]
    public async Task Refresh_LogsOneSummaryOfWhereSizesCameFrom()
    {
        var path = InitializeRepository();
        var configuration = Configuration();
        await using var report = new GitWizardReport(configuration);
        await using var discovery = await report.DiscoverRepositoryPathsAsync(
            new DiscoveryRequest(configuration, DiscoveryPurpose.Rebuild, false, false, []),
            CreateCoordinator(), null, CancellationToken.None);

        var log = await CaptureLogAsync(() =>
        {
            report.Refresh([path]);
            return Task.CompletedTask;
        });

        Assert.That(log, Does.Contain("Refresh sizes: 1 from the discovery index; 0 walked (0 had no index size, 0 refreshed without"));
    }

    [TestCase(false), TestCase(true), NonParallelizable]
    public async Task Refresh_WhenValidationFails_DoesNotRecordSizeSources(bool fetchRemotes)
    {
        var path = InitializeRepository();
        var configuration = Configuration();
        await using var report = new GitWizardReport(configuration);
        await using var discovery = await report.DiscoverRepositoryPathsAsync(
            new DiscoveryRequest(configuration, DiscoveryPurpose.Rebuild, false, false, []),
            CreateCoordinator(), null, CancellationToken.None);
        Directory.Move(Path.Combine(path, ".git"), Path.Combine(path, "not-git"));

        var log = await CaptureLogAsync(() =>
        {
            report.Refresh([path], fetchRemotes: fetchRemotes);
            return Task.CompletedTask;
        });

        Assert.That(log, Does.Not.Contain("Refresh sizes:"));
    }

    [Test, NonParallelizable]
    public async Task Refresh_AfterAFetch_LogsTheRepositoryAsRefreshedWithoutAnOfferedSize()
    {
        var path = InitializeRepository();
        var configuration = Configuration();
        await using var report = new GitWizardReport(configuration);
        await using var discovery = await report.DiscoverRepositoryPathsAsync(
            new DiscoveryRequest(configuration, DiscoveryPurpose.Rebuild, false, false, []),
            CreateCoordinator(), null, CancellationToken.None);

        var log = await CaptureLogAsync(() =>
        {
            report.Refresh([path], fetchRemotes: true);
            return Task.CompletedTask;
        });

        Assert.That(log, Does.Contain("Refresh sizes: 0 from the discovery index; 1 walked (0 had no index size, 1 refreshed without"));
    }

    [Test]
    public async Task Refresh_UsesTheIndexedSizeOnceAndThenWalksAgain()
    {
        var path = InitializeRepository();
        var configuration = Configuration();
        await using var report = new GitWizardReport(configuration);
        await using var discovery = await report.DiscoverRepositoryPathsAsync(
            new DiscoveryRequest(configuration, DiscoveryPurpose.Rebuild, false, false, []),
            CreateCoordinator(), null, CancellationToken.None);
        var indexedSize = (await discovery.RepositorySizes)[path];
        WriteFile(Path.Combine("repo", "written-after-discovery.bin"), 5000);

        report.Refresh([path]);
        var afterDiscovery = report.Repositories[path].SizeOnDisk;
        report.Refresh([path]);
        var afterSecondRefresh = report.Repositories[path].SizeOnDisk;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterDiscovery, Is.EqualTo(indexedSize));
            Assert.That(afterSecondRefresh, Is.EqualTo(indexedSize + 5000));
            Assert.That(afterSecondRefresh, Is.EqualTo(GitWizardRepository.ComputeDirectorySize(path)));
        }
    }

    [Test]
    public async Task Refresh_AfterAFetch_WalksInsteadOfUsingTheIndexedSize()
    {
        var path = InitializeRepository();
        var configuration = Configuration();
        await using var report = new GitWizardReport(configuration);
        await using var discovery = await report.DiscoverRepositoryPathsAsync(
            new DiscoveryRequest(configuration, DiscoveryPurpose.Rebuild, false, false, []),
            CreateCoordinator(), null, CancellationToken.None);
        WriteFile(Path.Combine("repo", "written-after-discovery.bin"), 5000);

        report.Refresh([path], fetchRemotes: true);

        Assert.That(report.Repositories[path].SizeOnDisk, Is.EqualTo(GitWizardRepository.ComputeDirectorySize(path)));
    }

    [Test]
    public async Task GenerateReport_CreatesRepositoryRowsBeforePendingSizeCompletes()
    {
        var path = InitializeRepository();
        var configuration = Configuration();
        var sizeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSize = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repositoryCreated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IReadOnlyDictionary<string, long>? batchSizes = null;
        var handler = new RecordingUpdateHandler
        {
            CreatingRepository = _ => repositoryCreated.TrySetResult()
        };
        var reportTask = GitWizardReport.GenerateReportAsync(configuration, null, handler,
            new GitWizardReportOptions
            {
                DiscoveryCoordinator = CreateCoordinator((index, paths, cancellationToken) =>
                {
                    batchSizes = RepositorySizeCalculator.Default.Compute(index, paths, cancellationToken);
                    sizeStarted.TrySetResult();
                    releaseSize.Task.GetAwaiter().GetResult();
                    return batchSizes;
                }),
                RetainDiscoveryIndex = true,
                DiscoveryPurpose = DiscoveryPurpose.Rebuild
            });
        GitWizardReport report;
        try
        {
            await sizeStarted.Task;
            await repositoryCreated.Task;
            Assert.That(reportTask.IsCompleted, Is.False);
            WriteFile(Path.Combine("repo", "written-after-discovery.bin"), 5000);
        }
        finally
        {
            releaseSize.TrySetResult();
            report = await reportTask;
        }

        await using (report)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(batchSizes, Is.Not.Null);
                Assert.That(report.Repositories[path].SizeOnDisk, Is.EqualTo(batchSizes![path]));
            }
        }
    }

    [Test]
    public async Task GenerateReport_WhenSizePassFails_WalksTheRepository()
    {
        var path = InitializeRepository();
        var configuration = Configuration();
        GitWizardReport report = null!;
        var log = await CaptureLogAsync(() =>
        {
            Assert.DoesNotThrowAsync(async () => report = await GitWizardReport.GenerateReportAsync(configuration, null, null,
                new GitWizardReportOptions
                {
                    DiscoveryCoordinator = CreateCoordinator((_, _, _) => throw new InvalidDataException("Size pass failed.")),
                    RetainDiscoveryIndex = true,
                    DiscoveryPurpose = DiscoveryPurpose.Rebuild
                }));
            return Task.CompletedTask;
        });

        await using (report)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(report.Repositories[path].SizeOnDisk, Is.EqualTo(GitWizardRepository.ComputeDirectorySize(path)));
                Assert.That(report.Repositories[path].RefreshError, Is.Null);
                Assert.That(log, Does.Contain("Refresh sizes: 0 from the discovery index; 1 walked (1 had no index size, 0 refreshed without"));
            }
        }
    }
}

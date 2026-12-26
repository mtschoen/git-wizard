using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

[TestFixture, NonParallelizable]
public class LocalFilesCacheGuardTests
{
    LocalFilesSandbox? _sandbox;
    bool _previousVerbose;

    [SetUp]
    public void SetUp()
    {
        _previousVerbose = GitWizardLog.VerboseMode;
        _sandbox = new LocalFilesSandbox();
    }

    [TearDown]
    public void TearDown()
    {
        _sandbox?.Dispose();
        _sandbox = null;
        GitWizardLog.VerboseMode = _previousVerbose;
    }

    [TestCase(false)]
    [TestCase(true)]
    public void DeleteAllRefusesBeforeChangingAnyFiles(bool populated)
    {
        LocalFiles.EnsureLocalFolderExists();
        var root = LocalFiles.GetLocalFilesPath();
        var cache = MftIndexCachePolicy.GetCacheRoot(root);
        Directory.CreateDirectory(cache);
        var configuration = Path.Combine(root, "config.json");
        var list = LocalFiles.GetCachedRepositoryListPath();
        File.WriteAllText(configuration, "configuration sentinel");
        File.WriteAllText(list, "repository sentinel");
        var block = Path.Combine(cache, "block-sentinel.mlix");
        if (populated)
        {
            File.WriteAllText(block, "block sentinel");
        }

        var before = Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.ReadAllBytes);
        Assert.That(LocalFiles.TryDeleteAllLocalFiles(out var refusal), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refusal, Does.Contain("mft-index"));
            Assert.That(Directory.Exists(cache), Is.True);
            Assert.That(Directory.GetFiles(root, "*", SearchOption.AllDirectories),
                Is.EquivalentTo(before.Keys));
        }
        foreach (var pair in before)
        {
            Assert.That(File.ReadAllBytes(pair.Key), Is.EqualTo(pair.Value));
        }
    }

    [Test]
    public void ClearCacheLeavesPersistentBlocksAndConfiguration()
    {
        LocalFiles.EnsureLocalFolderExists();
        var root = LocalFiles.GetLocalFilesPath();
        var cache = MftIndexCachePolicy.GetCacheRoot(root);
        Directory.CreateDirectory(cache);
        var block = Path.Combine(cache, "sentinel.mlix");
        var configuration = Path.Combine(root, "config.json");
        File.WriteAllText(block, "block sentinel");
        File.WriteAllText(configuration, "configuration sentinel");
        File.WriteAllText(LocalFiles.GetCachedRepositoryListPath(), "repository sentinel");
        File.WriteAllText(GitWizardReport.GetCachedReportPath(), "{}");
        LocalFiles.ClearCache();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(block), Is.EqualTo("block sentinel"));
            Assert.That(File.ReadAllText(configuration), Is.EqualTo("configuration sentinel"));
            Assert.That(File.Exists(LocalFiles.GetCachedRepositoryListPath()), Is.False);
            Assert.That(File.Exists(GitWizardReport.GetCachedReportPath()), Is.False);
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void ClearCache_RemovesExistingFiles_AndDoesNotThrowWhenAbsent(bool createRepoList, bool createReport)
    {
        LocalFiles.EnsureLocalFolderExists();
        var repoListPath = LocalFiles.GetCachedRepositoryListPath();
        var reportPath = GitWizardReport.GetCachedReportPath();
        if (createRepoList)
        {
            File.WriteAllText(repoListPath, "path1\npath2");
        }

        if (createReport)
        {
            File.WriteAllText(reportPath, "{}");
        }

        Assert.DoesNotThrow(LocalFiles.ClearCache);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(repoListPath), Is.False);
            Assert.That(File.Exists(reportPath), Is.False);
        }
    }

    [Test]
    public async Task ClearCache_InvalidatesInMemoryCachedReport()
    {
        var report = new GitWizardReport();
        report.Repositories["/repo/cached"] = new GitWizardRepository("/repo/cached");
        await report.SaveAsync(GitWizardReport.GetCachedReportPath());

        var loaded = await GitWizardReport.GetCachedReportAsync();
        Assert.That(loaded, Is.Not.Null);

        LocalFiles.ClearCache();

        var afterClear = await GitWizardReport.GetCachedReportAsync();
        Assert.That(afterClear, Is.Null);
    }

    [Test]
    public void DeleteAbsentRootSucceeds()
    {
        var root = LocalFiles.GetLocalFilesPath();
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }

        var deleted = LocalFiles.TryDeleteAllLocalFiles(out var refusal);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deleted, Is.True);
            Assert.That(refusal, Is.Null);
        }
    }

    [Test]
    public void DeleteOrdinaryNestedFilesSucceeds()
    {
        var root = LocalFiles.GetLocalFilesPath();
        var nested = Path.Combine(root, "ordinary");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "sentinel.txt"), "ordinary file");
        File.WriteAllText(Path.Combine(root, "top-level.txt"), "ordinary file");
        Assert.That(LocalFiles.TryDeleteAllLocalFiles(out var refusal), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refusal, Is.Null);
            Assert.That(Directory.Exists(root), Is.False);
        }
    }

    [Test]
    public async Task ViewModelShowsRefusalInsteadOfSuccess()
    {
        var cache = MftIndexCachePolicy.GetCacheRoot(LocalFiles.GetLocalFilesPath());
        Directory.CreateDirectory(cache);
        var sentinel = Path.Combine(cache, "sentinel.mlix");
        await File.WriteAllTextAsync(sentinel, "retained");
        var dialogs = new StubUserDialogs();
        await using var viewModel = TestViewModels.Create(dialogs: dialogs);
        await viewModel.IndexCache.DeleteAllLocalFilesAsync();
        Assert.That(dialogs.AlertCalls, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dialogs.AlertCalls.Single().Title, Is.EqualTo("Files Not Deleted"));
            Assert.That(dialogs.AlertCalls.Single().Message, Does.Contain("mft-index"));
            Assert.That(await File.ReadAllTextAsync(sentinel), Is.EqualTo("retained"));
        }
    }

    [Test]
    public async Task ViewModelReportsSuccessWithoutCache()
    {
        await File.WriteAllTextAsync(Path.Combine(LocalFiles.GetLocalFilesPath(), "sentinel.txt"), "ordinary file");
        var dialogs = new StubUserDialogs();
        await using var viewModel = TestViewModels.Create(dialogs: dialogs);
        await viewModel.IndexCache.DeleteAllLocalFilesAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dialogs.AlertCalls.Single().Title, Is.EqualTo("Files Deleted"));
            Assert.That(Directory.Exists(LocalFiles.GetLocalFilesPath()), Is.False);
        }
    }
}

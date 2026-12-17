using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

[TestFixture, NonParallelizable]
public class LocalFilesTests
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

    [Test]
    public async Task CachedRepositoryPaths_RoundTrip()
    {
        string[] paths = ["/repo/one", "", " /repo/two "];
        await LocalFiles.SaveCachedRepositoryPathsAsync(paths);

        var actual = await LocalFiles.GetCachedRepositoryPathsAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(LocalFiles.GetCachedRepositoryListPath()), Is.True);
            Assert.That(actual, Is.EqualTo(["/repo/one", "/repo/two"]));
        }
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   \n  \n  ")]
    public async Task CachedRepositoryPaths_MissingOrBlank_ReturnsNull(string? content)
    {
        var path = LocalFiles.GetCachedRepositoryListPath();
        if (content is not null)
        {
            await File.WriteAllTextAsync(path, content);
        }

        var actual = await LocalFiles.GetCachedRepositoryPathsAsync();
        Assert.That(actual, Is.Null);
    }

    [Test]
    public async Task SaveCachedRepositoryPaths_CreatesDirectory_WhenHomeDeleted()
    {
        var localPath = LocalFiles.GetLocalFilesPath();
        if (Directory.Exists(localPath))
        {
            Directory.Delete(localPath, recursive: true);
        }

        await LocalFiles.SaveCachedRepositoryPathsAsync(["/test"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(localPath), Is.True);
            Assert.That(File.Exists(LocalFiles.GetCachedRepositoryListPath()), Is.True);
        }
    }

    [Test]
    public void GetLocalFilesSize_WithContent_ReturnsPositive()
    {
        LocalFiles.EnsureLocalFolderExists();
        File.WriteAllText(Path.Combine(LocalFiles.GetLocalFilesPath(), "dummy.txt"), "some content here");

        var size = LocalFiles.GetLocalFilesSize();
        Assert.That(size, Is.GreaterThan(0));
    }

    [Test]
    public void GetLocalFilesSize_WithSubdirectories_IncludesAll()
    {
        LocalFiles.EnsureLocalFolderExists();
        var subDir = Path.Combine(LocalFiles.GetLocalFilesPath(), "subdir");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "nested.txt"), "nested content");

        var size = LocalFiles.GetLocalFilesSize();
        Assert.That(size, Is.GreaterThan(0));
    }

    [Test]
    public void GetLocalFilesSize_ReturnsZero_WhenFolderDoesNotExist()
    {
        var localPath = LocalFiles.GetLocalFilesPath();
        if (Directory.Exists(localPath))
        {
            Directory.Delete(localPath, recursive: true);
        }

        var size = LocalFiles.GetLocalFilesSize();
        Assert.That(size, Is.Zero);
    }

    [Test]
    public void GetLocalFilesSize_ReturnsNonNegative()
    {
        var size = LocalFiles.GetLocalFilesSize();
        Assert.That(size, Is.GreaterThanOrEqualTo(0L));
    }

    [Test]
    public void EnsureLocalFolderExists_Idempotent()
    {
        LocalFiles.EnsureLocalFolderExists();
        Assert.That(Directory.Exists(LocalFiles.GetLocalFilesPath()), Is.True);
        LocalFiles.EnsureLocalFolderExists();
        Assert.That(Directory.Exists(LocalFiles.GetLocalFilesPath()), Is.True);
    }

    [Test]
    public void GetLogFolderPath_ContainsLogsAndLocalFilesPath()
    {
        var localPath = LocalFiles.GetLocalFilesPath();
        var logPath = LocalFiles.GetLogFolderPath();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(logPath, Does.Contain("Logs"));
            Assert.That(logPath, Does.Contain(localPath));
        }
    }

    [Test]
    public void GetCachedRepositoryListPath_ReturnsCorrectPath()
    {
        var localPath = LocalFiles.GetLocalFilesPath();
        var cachedPath = LocalFiles.GetCachedRepositoryListPath();
        Assert.That(cachedPath, Does.EndWith(Path.Combine(localPath, "repositories.txt")));
    }

    [Test]
    public void GetLocalFilesSize_UnreadableSubdirectory_IsSkippedAndTheRestStillCounted()
    {
        LocalFiles.EnsureLocalFolderExists();
        var localPath = LocalFiles.GetLocalFilesPath();
        File.WriteAllBytes(Path.Combine(localPath, "readable.txt"), "12345"u8);
        var locked = Path.Combine(localPath, "locked");
        Directory.CreateDirectory(locked);
        File.WriteAllBytes(Path.Combine(locked, "hidden-from-count.txt"), "123456789"u8);
        using var restore = DeniedDirectory.Deny(locked);

        Assert.That(LocalFiles.GetLocalFilesSize(), Is.EqualTo(5));
    }

    [Test]
    public void TryDeleteAllLocalFiles_EntryThatCannotBeDeleted_RefusesWithTheReasonAndKeepsTheFolder()
    {
        LocalFiles.EnsureLocalFolderExists();
        var localPath = LocalFiles.GetLocalFilesPath();
        var locked = Path.Combine(localPath, "locked");
        Directory.CreateDirectory(locked);
        File.WriteAllText(Path.Combine(locked, "inside.txt"), "kept");
        using (DeniedDirectory.Deny(locked))
        {
            var deleted = LocalFiles.TryDeleteAllLocalFiles(out var refusal);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(deleted, Is.False);
                Assert.That(refusal, Does.StartWith("Could not delete all local files: "));
                Assert.That(Directory.Exists(localPath), Is.True);
            }
        }
    }
}

using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

[TestFixture, NonParallelizable]
public partial class LocalFilesTests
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

    [Test, Platform("Win")]
    [Category("OsSpecific")]
    public async Task CachedRepositoryPaths_Windows_PreservesTrailingSpacesOnFullyQualifiedPaths()
    {
        string[] paths =
        [
            @"C:\repos\leaf ",
            @"\\server\share\leaf ",
            @"\\?\C:\repos\extended ",
            " /repo/two ",
            @"  C:\repos\leading-padded "
        ];
        await LocalFiles.SaveCachedRepositoryPathsAsync(paths);

        var actual = await LocalFiles.GetCachedRepositoryPathsAsync();
        Assert.That(actual, Is.EqualTo([
            @"C:\repos\leaf ",
            @"\\server\share\leaf ",
            @"\\?\C:\repos\extended ",
            "/repo/two",
            @"C:\repos\leading-padded"
        ]));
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
    public async Task SaveCachedRepositoryPaths_ReplacesFile_SoAnExistingLinkKeepsThePreviousList()
    {
        var path = LocalFiles.GetCachedRepositoryListPath();
        var alias = path + ".alias";
        await LocalFiles.SaveCachedRepositoryPathsAsync(["/old/one", "/old/two"]);
        Assume.That(TryCreateHardLink(path, alias), Is.True, "hard links are unavailable on this volume");

        // A hard link shares the file's data: an in-place write changes it, an atomic replacement does not.
        await LocalFiles.SaveCachedRepositoryPathsAsync(["/new/one"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await File.ReadAllTextAsync(alias, TestContext.CurrentContext.CancellationToken),
                Does.Contain("/old/two"));
            Assert.That(await LocalFiles.GetCachedRepositoryPathsAsync(TestContext.CurrentContext.CancellationToken),
                Is.EqualTo(["/new/one"]));
        }
    }

    [Test]
    public async Task SaveCachedRepositoryPaths_WhenCancelledBeforeWriting_KeepsListAndLeavesNoTemporaryFile()
    {
        var path = LocalFiles.GetCachedRepositoryListPath();
        await LocalFiles.SaveCachedRepositoryPathsAsync(["/old/one"]);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        Assert.CatchAsync<OperationCanceledException>(
            async () => await LocalFiles.SaveCachedRepositoryPathsAsync(["/new/one"], cancellation.Token));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await LocalFiles.GetCachedRepositoryPathsAsync(TestContext.CurrentContext.CancellationToken),
                Is.EqualTo(["/old/one"]));
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)!, "repositories.txt*"), Has.Length.EqualTo(1));
        }
    }

    [Test]
    public async Task SaveCachedRepositoryPaths_CreatingOrReplacingTheList_InvokesOwnershipRepairEachTime()
    {
        LocalFiles.EnsureLocalFolderExists();
        var previous = LocalFiles.LocalEntryCreated;
        var repairs = 0;
        LocalFiles.LocalEntryCreated = () => repairs++;
        try
        {
            await LocalFiles.SaveCachedRepositoryPathsAsync(["/new/one"]);
            await LocalFiles.SaveCachedRepositoryPathsAsync(["/new/two"]);
        }
        finally
        {
            LocalFiles.LocalEntryCreated = previous;
        }

        Assert.That(repairs, Is.EqualTo(2));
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

    [Test, Platform("Win")]
    [Category("OsSpecific")]
    public void GetLocalFilesSize_DirectoryLinkToFile_IsSkippedAndTheRestStillCounted()
    {
        LocalFiles.EnsureLocalFolderExists();
        var localPath = LocalFiles.GetLocalFilesPath();
        File.WriteAllBytes(Path.Combine(localPath, "readable.txt"), "12345"u8);
        var fileTarget = Path.Combine(localPath, "target.txt");
        File.WriteAllText(fileTarget, "target");
        Directory.CreateSymbolicLink(Path.Combine(localPath, "invalid-directory"), fileTarget);

        Assert.That(LocalFiles.GetLocalFilesSize(), Is.EqualTo(11));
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

    static bool TryCreateHardLink(string existingPath, string linkPath)
    {
        return OperatingSystem.IsWindows()
            ? CreateHardLinkWindows(linkPath, existingPath, IntPtr.Zero)
            : CreateHardLinkPosix(existingPath, linkPath) == 0;
    }

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true,
        StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool CreateHardLinkWindows(string linkPath, string existingPath, IntPtr securityAttributes);

    [System.Runtime.InteropServices.LibraryImport("libc", EntryPoint = "link", SetLastError = true,
        StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf8)]
    private static partial int CreateHardLinkPosix(string existingPath, string linkPath);
}

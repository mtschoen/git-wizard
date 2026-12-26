using System.Text;
using System.Text.Json.Nodes;
using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

/// <summary>
/// Tests for the asynchronous report persistence paths: <c>SaveAsync</c>,
/// <c>ReadJsonObjectFromFileAsync</c>, <c>MergeIntoFileAsync</c> and the shared
/// <c>WriteAtomicAsync</c> atomic write: an atomic temp-file-then-move write, a merge
/// that keeps untouched entries, and cancellation behaviour.
/// </summary>
[TestFixture, NonParallelizable]
public class GitWizardReportAsyncPersistenceTests
{
    const string OldContent = "{\"old\": true}";
    const string NewContent = "{\"new\": true}";

    [Test]
    public async Task SaveAsync_RoundTripsReport_AndLeavesNoTempFiles()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "nested", "report.json");
        var report = new GitWizardReport { SchemaVersion = "0.0" };
        report.Repositories["/new/repo"] = new GitWizardRepository("/new/repo");

        await report.SaveAsync(path);

        var root = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        string[] expectedFiles = [path];
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)root["SchemaVersion"], Is.EqualTo(GitWizardReport.CurrentSchemaVersion));
            Assert.That(root["Repositories"]!.AsObject().ContainsKey("/new/repo"), Is.True);
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(path)!), Is.EqualTo(expectedFiles));
        }
    }

    [Test]
    public async Task SaveAsync_ReplacesExistingFile()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "report.json");
        await File.WriteAllTextAsync(path, OldContent);
        var report = new GitWizardReport { SchemaVersion = "0.0" };
        report.Repositories["/new/repo"] = new GitWizardRepository("/new/repo");

        await report.SaveAsync(path);

        var root = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.ContainsKey("old"), Is.False);
            Assert.That(root["Repositories"]!.AsObject().ContainsKey("/new/repo"), Is.True);
            Assert.That(Directory.GetFiles(directory.Path), Has.Length.EqualTo(1));
        }
    }

    [Test]
    public async Task SaveAsync_WhenTargetIsDirectory_ThrowsAndLeavesNoTempFiles()
    {
        using var directory = new TempDirectory();
        var target = Path.Combine(directory.Path, "directory-target");
        Directory.CreateDirectory(target);

        Assert.That(async () => await new GitWizardReport().SaveAsync(target),
            Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(target), Is.True);
            Assert.That(Directory.GetFiles(directory.Path, "*.tmp"), Is.Empty);
        }
    }

    [Test]
    public async Task SaveAsync_WhenAlreadyCancelled_ThrowsWithoutSerializingAndKeepsExistingFile_Issue772()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "report.json");
        await File.WriteAllTextAsync(path, OldContent);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var repository = new GitWizardRepository(Path.Combine(directory.Path, "cyclic"));
        typeof(GitWizardRepository).GetProperty(nameof(GitWizardRepository.Submodules))!
            .SetValue(repository, new SortedDictionary<string, GitWizardRepository?>(StringComparer.Ordinal) { ["self"] = repository },
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance, null, null, null);
        var report = new GitWizardReport
        {
            SchemaVersion = "0.0",
            Repositories = { [repository.WorkingDirectory!] = repository }
        };

        Assert.ThrowsAsync<OperationCanceledException>(async () => await report.SaveAsync(path, cancellation.Token));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.SchemaVersion, Is.EqualTo("0.0"));
            Assert.That(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken), Is.EqualTo(OldContent));
            Assert.That(Directory.GetFiles(directory.Path), Has.Length.EqualTo(1));
        }

        await report.DisposeAsync();
    }

    [Test]
    [Category("OsSpecific")]
    public async Task WriteAtomicAsync_WhenDestinationIsReadOnly_ThrowsNamingTheDestinationAndKeepsIt()
    {
        Assume.That(OperatingSystem.IsWindows(), "Only Windows refuses to replace a read-only file.");
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "report.json");
        await File.WriteAllTextAsync(path, OldContent);
        File.SetAttributes(path, FileAttributes.ReadOnly);

        try
        {
            var failure = Assert.ThrowsAsync<UnauthorizedAccessException>(
                async () => await GitWizardReport.WriteAtomicAsync(path,
                    (stream, token) => stream.WriteAsync(Encoding.UTF8.GetBytes(NewContent), token).AsTask(),
                    CancellationToken.None));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(failure.Message, Does.Contain(path));
                Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo(OldContent));
                Assert.That(Directory.GetFiles(directory.Path), Has.Length.EqualTo(1));
            }
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Test]
    public async Task WriteAtomicAsync_WhenCancelledWhileWriting_ThrowsAndKeepsExistingFile()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "report.json");
        await File.WriteAllTextAsync(path, OldContent);
        using var cancellation = new CancellationTokenSource();
        string? tempPath = null;

        // A controlled writer is the only deterministic boundary here: the first write proves the
        // temp file exists, then cancellation lands before the second one can be issued.
        async Task WritePartialContent(Stream stream, CancellationToken token)
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes("{\"new\": "), token);
            tempPath = ((FileStream)stream).Name;
            await cancellation.CancelAsync();
            await stream.WriteAsync(Encoding.UTF8.GetBytes("true}"), token);
        }

        // A cancelled overlapped write surfaces as TaskCanceledException, so the contract asserted
        // here is "a cancellation propagated", not one exact BCL exception type.
        Assert.CatchAsync<OperationCanceledException>(
            async () => await GitWizardReport.WriteAtomicAsync(path, WritePartialContent, cancellation.Token));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tempPath, Is.Not.Null);
            Assert.That(File.Exists(tempPath), Is.False);
            Assert.That(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken), Is.EqualTo(OldContent));
            Assert.That(Directory.GetFiles(directory.Path), Has.Length.EqualTo(1));
        }
    }

    [Test]
    public async Task WriteAtomicAsync_WhenCancelledBeforeReplacement_ThrowsAndKeepsExistingFile()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "report.json");
        await File.WriteAllTextAsync(path, OldContent);
        using var cancellation = new CancellationTokenSource();
        string? tempPath = null;

        // The content write completes and only then is the token cancelled, so this exercises the
        // pre-rename check: without it the finished temp file would replace the destination.
        async Task WriteFullContent(Stream stream, CancellationToken token)
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(NewContent), token);
            tempPath = ((FileStream)stream).Name;
            await cancellation.CancelAsync();
        }

        Assert.ThrowsAsync<OperationCanceledException>(
            async () => await GitWizardReport.WriteAtomicAsync(path, WriteFullContent, cancellation.Token));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tempPath, Is.Not.Null);
            Assert.That(File.Exists(tempPath), Is.False);
            Assert.That(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken), Is.EqualTo(OldContent));
            Assert.That(Directory.GetFiles(directory.Path), Has.Length.EqualTo(1));
        }
    }

    [Test, Platform("Win")]
    [Category("OsSpecific")]
    public async Task WriteAtomicAsync_WhenTempCleanupFails_PreservesTheOriginalFailure()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "report.json");
        await File.WriteAllTextAsync(path, OldContent);
        string? tempPath = null;

        Task FailAndLockTempFile(Stream stream, CancellationToken token)
        {
            tempPath = ((FileStream)stream).Name;
            File.SetAttributes(tempPath, FileAttributes.ReadOnly);
            throw new InvalidDataException("write failed");
        }

        var failure = Assert.ThrowsAsync<InvalidDataException>(
            async () => await GitWizardReport.WriteAtomicAsync(path, FailAndLockTempFile, CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure.Message, Is.EqualTo("write failed"));
            Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo(OldContent));
            Assert.That(tempPath, Is.Not.Null);
            Assert.That(File.Exists(tempPath), Is.True);
        }
        File.SetAttributes(tempPath!, FileAttributes.Normal);
    }

    [Test]
    public async Task ReadJsonObjectFromFileAsync_ReadsObject()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "report.json");
        await File.WriteAllTextAsync(path, "{\"SchemaVersion\": \"1.0\"}");

        var root = await GitWizardReport.ReadJsonObjectFromFileAsync(path);

        Assert.That((string?)root?["SchemaVersion"], Is.EqualTo("1.0"));
    }

    [Test]
    public async Task ReadJsonObjectFromFileAsync_ReturnsNull_WhenMissingOrMalformed()
    {
        using var directory = new TempDirectory();
        var malformed = Path.Combine(directory.Path, "bad.json");
        await File.WriteAllTextAsync(malformed, "{ not json");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await GitWizardReport.ReadJsonObjectFromFileAsync(Path.Combine(directory.Path, "missing.json")), Is.Null);
            Assert.That(await GitWizardReport.ReadJsonObjectFromFileAsync(malformed), Is.Null);
        }
    }

    [Test]
    public async Task ReadJsonObjectFromFileAsync_WhenAlreadyCancelled_Throws()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "report.json");
        await File.WriteAllTextAsync(path, "{}");
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        Assert.ThrowsAsync<OperationCanceledException>(
            async () => await GitWizardReport.ReadJsonObjectFromFileAsync(path, cancellation.Token));
    }

    [Test]
    public async Task MergeIntoFileAsync_KeepsUntouchedEntries_AndStampsSchemaVersion()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        using var directory = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(directory.Path, "report.json");
        var existing = new JsonObject
        {
            ["SchemaVersion"] = "0.0",
            ["Repositories"] = new JsonObject { ["/untouched"] = new JsonObject { ["Marker"] = "kept" } },
        };
        await File.WriteAllTextAsync(savePath, existing.ToJsonString());
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();

        var merged = await GitWizardReport.MergeIntoFileAsync(savePath, configuration, [repository.Path]);

        var onDisk = JsonNode.Parse(await File.ReadAllTextAsync(savePath))!.AsObject();
        var repositories = onDisk["Repositories"]!.AsObject();
        var key = repository.Path;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)repositories["/untouched"]!["Marker"], Is.EqualTo("kept"));
            Assert.That(repositories.ContainsKey(key), Is.True);
            Assert.That((string?)onDisk["SchemaVersion"], Is.EqualTo(GitWizardReport.CurrentSchemaVersion));
            Assert.That(merged.Repositories.ContainsKey(key), Is.True);
            Assert.That(Directory.GetFiles(directory.Path), Has.Length.EqualTo(1));
        }
    }

    [Test]
    public async Task MergeIntoFileAsync_CreatesFile_WhenMissing()
    {
        using var directory = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(directory.Path, "sub", "report.json");

        await GitWizardReport.MergeIntoFileAsync(savePath, GitWizardConfiguration.CreateDefaultConfiguration(), []);

        var onDisk = JsonNode.Parse(await File.ReadAllTextAsync(savePath))!.AsObject();
        Assert.That(onDisk["Repositories"], Is.InstanceOf<JsonObject>());
    }

    [Test]
    public async Task MergeIntoFileAsync_WhenAlreadyCancelled_ThrowsAndKeepsExistingFile()
    {
        using var directory = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(directory.Path, "report.json");
        await File.WriteAllTextAsync(savePath, OldContent);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        Assert.ThrowsAsync<OperationCanceledException>(async () => await GitWizardReport.MergeIntoFileAsync(
            savePath, GitWizardConfiguration.CreateDefaultConfiguration(), [], cancellationToken: cancellation.Token));

        Assert.That(await File.ReadAllTextAsync(savePath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(OldContent));
    }
}

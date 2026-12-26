using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

[TestFixture, NonParallelizable]
public class GitWizardReportPersistenceTests
{
    LocalFilesSandbox? _sandbox;
    string? _tempRoot;
    bool _previousVerbose;

    [SetUp]
    public void SetUp()
    {
        _previousVerbose = GitWizardLog.VerboseMode;
        _sandbox = new LocalFilesSandbox();
        _tempRoot = _sandbox.Path;
    }

    [TearDown]
    public void TearDown()
    {
        _sandbox?.Dispose();
        _sandbox = null;
        GitWizardLog.VerboseMode = _previousVerbose;
    }

    static GitWizardReport? LoadSync() => GitWizardReport.GetCachedReport();

    [Test]
    public void GetCachedReportPath_ReturnsCorrectPath()
    {
        var localPath = LocalFiles.GetLocalFilesPath();
        var cachedPath = GitWizardReport.GetCachedReportPath();
        Assert.That(cachedPath, Does.EndWith(Path.Combine(localPath, "report.json")));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SaveAndLoadCachedReport_RoundTrip(bool async)
    {
        var report = new GitWizardReport { SchemaVersion = "0.0" };
        report.Repositories["/repo/one"] = new GitWizardRepository("/repo/one");
        report.Repositories["/repo/two"] = new GitWizardRepository("/repo/two")
        {
            StatusTimeSeconds = 1.25,
            UseCliStatus = true
        };
        var lastWriteTimeUtc = new DateTimeOffset(2026, 10, 30, 11, 0, 0, TimeSpan.Zero);
        var lastUsedUtc = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero);
        report.NonRepositoryProbes["/repo/junk"] = new NonRepositoryProbeEntry
        {
            LastWriteTimeUtc = lastWriteTimeUtc,
            LastUsedUtc = lastUsedUtc,
            PolicyVersion = NonRepositoryProbeEntry.CurrentPolicyVersion,
        };

        var path = GitWizardReport.GetCachedReportPath();
        await report.SaveAsync(path);

        var savedRoot = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        var firstRepositoryJson = savedRoot["Repositories"]!["/repo/one"]!.AsObject();
        var secondRepositoryJson = savedRoot["Repositories"]!["/repo/two"]!.AsObject();

        TestUtilities.ResetStaticCaches();
        var loaded = async
            ? await GitWizardReport.GetCachedReportAsync()
            : LoadSync();

        Assert.That(loaded, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded!.SchemaVersion, Is.EqualTo(GitWizardReport.CurrentSchemaVersion));
            Assert.That(loaded.Repositories.Keys, Is.EqualTo(["/repo/one", "/repo/two"]));
            Assert.That(firstRepositoryJson.ContainsKey(nameof(GitWizardRepository.StatusTimeSeconds)), Is.False);
            Assert.That(firstRepositoryJson.ContainsKey(nameof(GitWizardRepository.UseCliStatus)), Is.False);
            Assert.That((double?)secondRepositoryJson[nameof(GitWizardRepository.StatusTimeSeconds)], Is.EqualTo(1.25));
            Assert.That((bool?)secondRepositoryJson[nameof(GitWizardRepository.UseCliStatus)], Is.True);
            Assert.That(loaded.Repositories["/repo/one"].StatusTimeSeconds, Is.Zero);
            Assert.That(loaded.Repositories["/repo/one"].UseCliStatus, Is.False);
            Assert.That(loaded.Repositories["/repo/two"].StatusTimeSeconds, Is.EqualTo(1.25));
            Assert.That(loaded.Repositories["/repo/two"].UseCliStatus, Is.True);
            Assert.That(loaded.NonRepositoryProbes.Keys, Is.EqualTo(["/repo/junk"]));
            Assert.That(loaded.NonRepositoryProbes["/repo/junk"].LastWriteTimeUtc, Is.EqualTo(lastWriteTimeUtc));
            Assert.That(loaded.NonRepositoryProbes["/repo/junk"].LastUsedUtc, Is.EqualTo(lastUsedUtc));
            Assert.That(loaded.NonRepositoryProbes["/repo/junk"].PolicyVersion,
                Is.EqualTo(NonRepositoryProbeEntry.CurrentPolicyVersion));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task GetCachedReport_WhenNoFile_ReturnsNull(bool async)
    {
        var result = async
            ? await GitWizardReport.GetCachedReportAsync()
            : LoadSync();
        Assert.That(result, Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task GetCachedReport_InvalidJson_ReturnsNull(bool async)
    {
        LocalFiles.EnsureLocalFolderExists();
        var path = GitWizardReport.GetCachedReportPath();
        await File.WriteAllTextAsync(path, "not valid json {{{");
        TestUtilities.ResetStaticCaches();

        var result = async
            ? await GitWizardReport.GetCachedReportAsync()
            : LoadSync();
        Assert.That(result, Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task GetCachedReport_SecondCall_ReturnsCachedInstance(bool async)
    {
        var report = new GitWizardReport();
        var path = GitWizardReport.GetCachedReportPath();
        await report.SaveAsync(path);

        var first = async
            ? await GitWizardReport.GetCachedReportAsync()
            : LoadSync();
        Assert.That(first, Is.Not.Null);

        var second = async
            ? await GitWizardReport.GetCachedReportAsync()
            : LoadSync();
        Assert.That(second, Is.SameAs(first));
    }

    [Test]
    public async Task SaveAsync_ToCachedReportPath_InvalidatesInMemoryCache_WhileOtherPathDoesNot()
    {
        var cachedPath = GitWizardReport.GetCachedReportPath();
        var initial = new GitWizardReport();
        initial.Repositories["/repo/initial"] = new GitWizardRepository("/repo/initial");
        await initial.SaveAsync(cachedPath);

        var loaded = await GitWizardReport.GetCachedReportAsync();
        Assert.That(loaded, Is.Not.Null);

        var otherReport = new GitWizardReport();
        otherReport.Repositories["/repo/other"] = new GitWizardRepository("/repo/other");
        await otherReport.SaveAsync(Path.Combine(_tempRoot!, "other-report.json"));

        var afterOtherSave = await GitWizardReport.GetCachedReportAsync();
        Assert.That(afterOtherSave, Is.SameAs(loaded),
            "Saving to a non-cache path must not invalidate the cached report.");

        var updated = new GitWizardReport();
        updated.Repositories["/repo/updated"] = new GitWizardRepository("/repo/updated");
        await updated.SaveAsync(cachedPath);

        var afterCacheSave = await GitWizardReport.GetCachedReportAsync();
        Assert.That(afterCacheSave, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterCacheSave, Is.Not.SameAs(loaded));
            Assert.That(afterCacheSave!.Repositories.Keys, Is.EqualTo(["/repo/updated"]));
        }
    }

    [Test]
    public async Task SaveAsync_CreatesDirectoryIfNeeded()
    {
        var report = new GitWizardReport();
        var nested = Path.Combine(_tempRoot!, "sub", "dir", "report.json");
        await report.SaveAsync(nested);

        Assert.That(File.Exists(nested), Is.True);
    }

    [Test]
    public async Task SaveAsync_StampsSchemaVersion_AndWritesValidJson()
    {
        var report = new GitWizardReport { SchemaVersion = "old" };
        report.Repositories["/repo/one"] = new GitWizardRepository("/repo/one");
        var path = Path.Combine(_tempRoot!, "version.json");
        await report.SaveAsync(path);

        var json = await File.ReadAllTextAsync(path);
        Assert.That(json, Does.Contain(GitWizardReport.CurrentSchemaVersion));
        var deserialized = JsonSerializer.Deserialize<GitWizardReport>(json);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deserialized!.SchemaVersion, Is.EqualTo(GitWizardReport.CurrentSchemaVersion));
            Assert.That(deserialized.Repositories.ContainsKey("/repo/one"), Is.True);
        }
    }

    [Test]
    public void SaveAsync_WhenPathIsADirectory_ThrowsAndLeavesDirectory()
    {
        var dir = Path.Combine(_tempRoot!, "gw-save-dir");
        Directory.CreateDirectory(dir);
        var report = new GitWizardReport();

        Assert.That(async () => await report.SaveAsync(dir),
            Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());

        Assert.That(Directory.Exists(dir), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SaveAsync_WritesReportAtomically_AndPreservesDirectoryInvariants(bool overwrite)
    {
        var dir = Path.Combine(_tempRoot!, "atomic_" + (overwrite ? "overwrite" : "new"), "sub");
        var path = Path.Combine(dir, "report.json");

        if (overwrite)
        {
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(path, "{\"old\": true}");
        }

        var report = new GitWizardReport { SchemaVersion = "0.0" };
        report.Repositories["/new/repo"] = new GitWizardRepository("/new/repo");
        await report.SaveAsync(path);

        Assert.That(File.Exists(path), Is.True);
        var jsonText = await File.ReadAllTextAsync(path);
        var root = JsonNode.Parse(jsonText)!.AsObject();

        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)root["SchemaVersion"], Is.EqualTo(GitWizardReport.CurrentSchemaVersion));
            var repos = root["Repositories"]!.AsObject();
            Assert.That(repos.ContainsKey("/new/repo"), Is.True);
            Assert.That(root.ContainsKey("old"), Is.False);
            var files = Directory.GetFiles(dir);
            Assert.That(files, Has.Length.EqualTo(1));
            Assert.That(files[0], Is.EqualTo(path));
        }
    }

    [Test]
    public void OrdinalSortedDictionaryConverter_ReadNullToken_ReturnsNull()
    {
        var converter = new OrdinalSortedDictionaryConverter<string>();
        var reader = new Utf8JsonReader("null"u8);
        Assert.That(reader.Read(), Is.True);

        var result = converter.Read(ref reader, typeof(SortedDictionary<string, string?>), new JsonSerializerOptions());

        Assert.That(result, Is.Null);
    }

    [TestCase("{ /* comment */ }", true, true, "Expected PropertyName token")]
    [TestCase("{\"key\":", false, false, "reading dictionary value")]
    [TestCase("{", false, false, "reading dictionary.")]
    public void OrdinalSortedDictionaryConverter_ReadMalformedObject_ThrowsJsonException(
        string json,
        bool allowComments,
        bool isFinalBlock,
        string expectedMessageFragment)
    {
        var converter = new OrdinalSortedDictionaryConverter<string>();
        var bytes = Encoding.UTF8.GetBytes(json);
        var readerOptions = allowComments
            ? new JsonReaderOptions { CommentHandling = JsonCommentHandling.Allow }
            : default;

        var failure = Assert.Throws<JsonException>(() =>
        {
            var reader = new Utf8JsonReader(bytes, isFinalBlock, new JsonReaderState(readerOptions));
            Assert.That(reader.Read(), Is.True);
            _ = converter.Read(ref reader, typeof(SortedDictionary<string, string?>), new JsonSerializerOptions());
        });

        Assert.That(failure.Message, Does.Contain(expectedMessageFragment));
    }
}

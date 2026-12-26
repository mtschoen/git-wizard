using System.Text.Json;
using GitWizard;
using GitWizard.CLI;
using GitWizardTests.TestSupport;
using LibGit2Sharp;
using static GitWizardTests.TestSupport.CliTestInvocation;

namespace GitWizardTests;

/// <summary>
/// Verifies that explicit <c>--paths</c> entries are canonicalized and deduplicated at CLI entry
/// across trailing-separator spellings (every OS) and case-differing spellings (case-insensitive volumes).
/// </summary>
[TestFixture]
[NonParallelizable]
public class ExplicitPathsCanonicalizationTests
{
    TempDirectory _tempDirectory = null!;
    string _canonicalRepository = null!;
    string _lowercaseRepository = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDirectory = new TempDirectory("gw-explicit-paths-");
        var root = Path.Combine(_tempDirectory.Path, "Root");
        var repositoryPath = Path.Combine(root, "Repo");
        Repository.Init(repositoryPath);
        using (var repository = new Repository(repositoryPath))
        {
            var filePath = Path.Combine(repositoryPath, "README.md");
            File.WriteAllText(filePath, "initial");
            Commands.Stage(repository, "README.md");
            var signature = new Signature("Test", "test@example.com", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            repository.Commit("Initial commit", signature, signature);
            repository.ApplyTag("v1");
        }

        _canonicalRepository = SearchPaths.ResolveOnDiskPath(repositoryPath);
        _lowercaseRepository = Path.Combine(Path.GetDirectoryName(_canonicalRepository)!, "repo");
    }

    [TearDown]
    public void TearDown()
    {
        _tempDirectory.Dispose();
    }

    void RequireCaseInsensitiveVolume()
    {
        if (!Directory.Exists(_lowercaseRepository))
        {
            Assert.Ignore("Case-differing spelling deduplication requires a case-insensitive volume.");
        }
    }

    string BuildPathsArgument(string[] spellings, bool usePathsFile)
    {
        if (!usePathsFile)
        {
            return string.Join(',', spellings);
        }

        var filePath = Path.Combine(_tempDirectory.Path, "paths.txt");
        File.WriteAllLines(filePath, spellings);
        return filePath;
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ParseExplicitPaths_TrailingSeparatorSpellings_DeduplicatesToCanonicalPath(bool usePathsFile)
    {
        var pathsArgument = BuildPathsArgument([_canonicalRepository, _canonicalRepository + Path.DirectorySeparatorChar], usePathsFile);

        var parsed = Program.ParseExplicitPaths(new RunConfiguration { PathsArgument = pathsArgument });

        Assert.That(parsed, Is.EqualTo([_canonicalRepository]));
    }

    [TestCase(false)]
    [TestCase(true)]
    [Category("OsSpecific")]
    public void ParseExplicitPaths_CaseDifferingSpellings_DeduplicatesToStoredCasing(bool usePathsFile)
    {
        RequireCaseInsensitiveVolume();
        var pathsArgument = BuildPathsArgument([_canonicalRepository, _lowercaseRepository], usePathsFile);

        var parsed = Program.ParseExplicitPaths(new RunConfiguration { PathsArgument = pathsArgument });

        Assert.That(parsed, Is.EqualTo([_canonicalRepository]));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Report_TrailingSeparatorSpellings_ListsRepositoryOnce(bool usePathsFile)
    {
        var pathsArgument = BuildPathsArgument([_canonicalRepository, _canonicalRepository + Path.DirectorySeparatorChar], usePathsFile);

        var result = await RunCliInProcessAsync("--json", "--rebuild-report", "--paths", pathsArgument);

        AssertSingleReportEntry(result);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Tags_TrailingSeparatorSpellings_ListsRepositoryOnce(bool usePathsFile)
    {
        var pathsArgument = BuildPathsArgument([_canonicalRepository, _canonicalRepository + Path.DirectorySeparatorChar], usePathsFile);

        var result = await RunCliInProcessAsync("tags", "--paths", pathsArgument);

        AssertSingleTagsEntry(result);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Contains_TrailingSeparatorSpellings_ListsRepositoryOnceWithEmptySharedBy(bool usePathsFile)
    {
        var pathsArgument = BuildPathsArgument([_canonicalRepository, _canonicalRepository + Path.DirectorySeparatorChar], usePathsFile);

        var result = await RunCliInProcessAsync("contains", "HEAD", "--paths", pathsArgument);

        AssertSingleContainsEntry(result);
    }

    [TestCase(false)]
    [TestCase(true)]
    [Category("OsSpecific")]
    public async Task Report_CaseDifferingSpellings_ListsRepositoryOnceInStoredCasing(bool usePathsFile)
    {
        RequireCaseInsensitiveVolume();
        var pathsArgument = BuildPathsArgument([_canonicalRepository, _lowercaseRepository], usePathsFile);

        var result = await RunCliInProcessAsync("--json", "--rebuild-report", "--paths", pathsArgument);

        AssertSingleReportEntry(result);
    }

    [TestCase(false)]
    [TestCase(true)]
    [Category("OsSpecific")]
    public async Task Tags_CaseDifferingSpellings_ListsRepositoryOnceInStoredCasing(bool usePathsFile)
    {
        RequireCaseInsensitiveVolume();
        var pathsArgument = BuildPathsArgument([_canonicalRepository, _lowercaseRepository], usePathsFile);

        var result = await RunCliInProcessAsync("tags", "--paths", pathsArgument);

        AssertSingleTagsEntry(result);
    }

    [TestCase(false)]
    [TestCase(true)]
    [Category("OsSpecific")]
    public async Task Contains_CaseDifferingSpellings_ListsRepositoryOnceWithEmptySharedBy(bool usePathsFile)
    {
        RequireCaseInsensitiveVolume();
        var pathsArgument = BuildPathsArgument([_canonicalRepository, _lowercaseRepository], usePathsFile);

        var result = await RunCliInProcessAsync("contains", "HEAD", "--paths", pathsArgument);

        AssertSingleContainsEntry(result);
    }

    void AssertSingleReportEntry((int ExitCode, string StandardOutput, string StandardError) result)
    {
        using var document = JsonDocument.Parse(result.StandardOutput);
        var entries = document.RootElement.GetProperty("Repositories").EnumerateObject().ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.AnyOf(0, 1), result.StandardError);
            Assert.That(entries, Has.Count.EqualTo(1));
            Assert.That(entries[0].Name, Is.EqualTo(_canonicalRepository));
            var hasRefreshError = entries[0].Value.TryGetProperty("RefreshError", out var refreshError);
            Assert.That(!hasRefreshError || refreshError.ValueKind == JsonValueKind.Null, Is.True);
        }
    }

    void AssertSingleTagsEntry((int ExitCode, string StandardOutput, string StandardError) result)
    {
        using var document = JsonDocument.Parse(result.StandardOutput);
        var repositories = document.RootElement.GetProperty("Repositories");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.Zero, result.StandardError);
            Assert.That(repositories.GetArrayLength(), Is.EqualTo(1));
            Assert.That(repositories[0].GetProperty("Path").GetString(), Is.EqualTo(_canonicalRepository));
            var tags = repositories[0].GetProperty("Tags");
            Assert.That(tags.GetArrayLength(), Is.EqualTo(1));
            Assert.That(tags[0].GetProperty("Name").GetString(), Is.EqualTo("v1"));
        }
    }

    void AssertSingleContainsEntry((int ExitCode, string StandardOutput, string StandardError) result)
    {
        using var document = JsonDocument.Parse(result.StandardOutput);
        var repositories = document.RootElement.GetProperty("Results")[0].GetProperty("Repositories");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.Zero, result.StandardError);
            Assert.That(repositories.GetArrayLength(), Is.EqualTo(1));
            Assert.That(repositories[0].GetProperty("Path").GetString(), Is.EqualTo(_canonicalRepository));
            var hasSharedBy = repositories[0].TryGetProperty("SharedBy", out var sharedBy);
            Assert.That(!hasSharedBy || sharedBy.GetArrayLength() == 0, Is.True);
        }
    }
}

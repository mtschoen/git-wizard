using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

[TestFixture, NonParallelizable]
public class GitWizardReportComparerRoundTripTests
{
    static readonly Signature Author = new("Test", "test@example.com", FixedTime.Offset);
    static readonly PropertyInfo WorktreesProperty =
        typeof(GitWizardRepository).GetProperty(nameof(GitWizardRepository.Worktrees))!;

    LocalFilesSandbox? _sandbox;
    static GitWizardReport? LoadSync() => GitWizardReport.GetCachedReport();
    [SetUp] public void SetUp() => _sandbox = new LocalFilesSandbox();
    [TearDown] public void TearDown() { _sandbox?.Dispose(); _sandbox = null; }

    [Test, Category("Slow")]
    public async Task GeneratedReport_RealGitWithSubmodulesAndWorktrees_RoundTripsOrdinalOrderAndLookups()
    {
        using var root = new TempDirectory("gw-cmp-e2e-");
        var repoB = CreateRealRepo(Path.Combine(root.Path, "RepoB"));
        var repoA = CreateRealRepo(Path.Combine(root.Path, "repoa"));
        var repoZ = CreateRealRepo(Path.Combine(root.Path, "repoz"));
        var repoUmlaut = CreateRealRepo(Path.Combine(root.Path, "repoä"));
        var upstreamUrl = CreateRealRepo(Path.Combine(root.Path, "upstream")).Replace('\\', '/');
        var worktreesDir = Directory.CreateDirectory(Path.Combine(root.Path, "worktrees")).FullName;
        foreach (var name in (string[])["subä", "subz", "suba", "SubB", "SubUninit"])
        {
            TempRepoFixture.RunGit(repoB, "-c", "protocol.file.allow=always", "-c", "user.email=test@example.com",
                "-c", "user.name=Test", "submodule", "add", upstreamUrl, name);
        }

        using (var gitRepo = new Repository(repoB))
        {
            gitRepo.Commit("add submodules", Author, Author);
            foreach (var name in (string[])["wtä", "wtz", "wta", "WtB"])
            {
                gitRepo.Worktrees.Add($"branch-{name}", Path.Combine(worktreesDir, name), isLocked: false);
            }
        }

        TempRepoFixture.RunGit(repoB, "submodule", "deinit", "-f", "SubUninit");

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        configuration.IncludeTempDirectories = true;
        await using var generated = await GitWizardReport.GenerateReportAsync(configuration,
            [repoUmlaut, repoZ, repoA, repoB], options: new GitWizardReportOptions { ComputeLocalCommitCount = false });

        var cachedPath = GitWizardReport.GetCachedReportPath();
        await generated.SaveAsync(cachedPath);
        var originalJson = await File.ReadAllTextAsync(cachedPath);
        TestUtilities.ResetStaticCaches();
        var loadedSync = LoadSync();
        await generated.SaveAsync(cachedPath);
        TestUtilities.ResetStaticCaches();
        var loadedAsync = await GitWizardReport.GetCachedReportAsync();
        string[] expectedRepos = [repoB, repoA, repoZ, repoUmlaut];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loadedSync, Is.Not.Null);
            Assert.That(loadedAsync, Is.Not.Null);
        }

        AssertRealGitParity(generated, loadedSync!, expectedRepos, repoB);
        AssertRealGitParity(generated, loadedAsync!, expectedRepos, repoB);
        var resavedPath = Path.Combine(root.Path, "resaved.json");
        await loadedAsync!.SaveAsync(resavedPath);
        AssertJsonKeyOrderMatches(originalJson, await File.ReadAllTextAsync(resavedPath), repoB);
    }

    [TestCase(false), TestCase(true)]
    public async Task RoundTrip_InMemoryMixedCaseAndNonAscii_PreservesOrdinalComparerOrderAndLookups(
        bool asyncLoad)
    {
        var report = BuildInMemoryReport();
        var cachedPath = GitWizardReport.GetCachedReportPath();
        await report.SaveAsync(cachedPath);

        var originalJson = await File.ReadAllTextAsync(cachedPath);
        TestUtilities.ResetStaticCaches();
        var loaded = asyncLoad ? await GitWizardReport.GetCachedReportAsync() : LoadSync();
        var direct = JsonSerializer.Deserialize<GitWizardReport>(originalJson);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded, Is.Not.Null);
            Assert.That(direct, Is.Not.Null);
        }

        AssertInMemoryParity(report, loaded!);
        AssertInMemoryParity(report, direct!);

        var resavedPath = Path.Combine(_sandbox!.Path, "resaved.json");
        await loaded!.SaveAsync(resavedPath);
        var resavedJson = await File.ReadAllTextAsync(resavedPath);
        AssertJsonKeyOrderMatches(originalJson, resavedJson, "/repos/RepoB");
        var resavedSubs = JsonNode.Parse(resavedJson)!["Repositories"]!["/repos/RepoB"]!["Submodules"]!.AsObject();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resavedSubs.ContainsKey("/repos/RepoB/SubUninit"), Is.True);
            Assert.That(resavedSubs["/repos/RepoB/SubUninit"], Is.Null);
        }
    }

    [Test]
    public async Task MergeIntoFileAsync_OrdersRepositoriesOrdinallyAndPreservesUntouchedFields()
    {
        using var root = new TempDirectory("gw-cmp-merge-");
        var repoB = CreateRealRepo(Path.Combine(root.Path, "RepoB"));
        var repoZ = CreateRealRepo(Path.Combine(root.Path, "repoz"));
        var repoA = Path.Combine(root.Path, "repoa");
        var repoUmlaut = Path.Combine(root.Path, "repoä");
        var savePath = Path.Combine(root.Path, "report.json");

        const string untouchedProbe = "/probes/UntouchedDir";
        var seed = new JsonObject
        {
            ["SchemaVersion"] = GitWizardReport.CurrentSchemaVersion,
            ["Repositories"] = new JsonObject
            {
                [repoUmlaut] = new JsonObject { ["CurrentBranch"] = "untouched-umlaut", ["CustomMarker"] = "kept-ä" },
                [repoA] = new JsonObject { ["CurrentBranch"] = "untouched-a", ["CustomMarker"] = "kept-a" },
            },
            ["NonRepositoryProbes"] = new JsonObject
            {
                [untouchedProbe] = new JsonObject { ["PolicyVersion"] = NonRepositoryProbeEntry.CurrentPolicyVersion },
            },
        };
        await File.WriteAllTextAsync(savePath, seed.ToJsonString());

        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        configuration.IncludeTempDirectories = true;
        var merged = await GitWizardReport.MergeIntoFileAsync(savePath, configuration, [repoZ, repoB],
            options: new GitWizardReportOptions { ComputeLocalCommitCount = false });

        string[] expectedOrder = [repoB, repoA, repoZ, repoUmlaut];
        var flippedProbe = ToggleLastSegmentCase(untouchedProbe);
        var probeFlippedMatches = SearchPaths.PathComparer.Equals(untouchedProbe, flippedProbe);
        var onDiskRepos = JsonNode.Parse(await File.ReadAllTextAsync(savePath))!["Repositories"]!.AsObject();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(merged.Repositories.Comparer, Is.EqualTo(StringComparer.Ordinal));
            Assert.That(merged.Repositories.Keys, Is.EqualTo(expectedOrder));
            Assert.That(merged.Repositories.ContainsKey(repoB), Is.True);
            Assert.That(merged.Repositories.TryGetValue(repoUmlaut, out _), Is.True);
            Assert.That(merged.Repositories.ContainsKey(ToggleLastSegmentCase(repoB)), Is.False);
            Assert.That(merged.NonRepositoryProbes.Comparer, Is.EqualTo(SearchPaths.PathComparer));
            Assert.That(merged.NonRepositoryProbes.ContainsKey(untouchedProbe), Is.True);
            Assert.That(merged.NonRepositoryProbes.TryGetValue(untouchedProbe, out _), Is.True);
            Assert.That(merged.NonRepositoryProbes.ContainsKey(flippedProbe), Is.EqualTo(probeFlippedMatches));
            Assert.That(onDiskRepos.Select(pair => pair.Key), Is.EqualTo(expectedOrder));
            Assert.That((string?)onDiskRepos[repoUmlaut]!["CustomMarker"], Is.EqualTo("kept-ä"));
            Assert.That((string?)onDiskRepos[repoA]!["CurrentBranch"], Is.EqualTo("untouched-a"));
        }
    }

    [Test]
    public async Task BoundaryCases_NullAbsentAndMalformedJson_HandledConsistently()
    {
        var report = new GitWizardReport { Repositories = { ["/plain"] = new GitWizardRepository("/plain") } };
        var path = Path.Combine(_sandbox!.Path, "plain.json");
        await report.SaveAsync(path);

        var savedJson = await File.ReadAllTextAsync(path);
        var savedRepo = JsonNode.Parse(savedJson)!["Repositories"]!["/plain"]!.AsObject();
        var loadedPlain = JsonSerializer.Deserialize<GitWizardReport>(savedJson)!;
        var loadedNulls = JsonSerializer.Deserialize<GitWizardReport>("{\"Repositories\":{\"/r\":{\"Submodules\":null,\"Worktrees\":null}}}")!;
        var loadedEmpty = JsonSerializer.Deserialize<GitWizardReport>("{}")!;
        var loadedNullProbes = JsonSerializer.Deserialize<GitWizardReport>("{\"NonRepositoryProbes\":null}")!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(savedRepo.ContainsKey(nameof(GitWizardRepository.Submodules)), Is.False);
            Assert.That(savedRepo.ContainsKey(nameof(GitWizardRepository.Worktrees)), Is.False);
            Assert.That(loadedPlain.Repositories["/plain"].Submodules, Is.Null);
            Assert.That(loadedPlain.Repositories["/plain"].Worktrees, Is.Null);
            Assert.That(loadedNulls.Repositories["/r"].Submodules, Is.Null);
            Assert.That(loadedNulls.Repositories["/r"].Worktrees, Is.Null);
            Assert.That(loadedEmpty.NonRepositoryProbes, Is.Not.Null);
            Assert.That(loadedEmpty.NonRepositoryProbes, Is.Empty);
            Assert.That(loadedEmpty.NonRepositoryProbes.Comparer, Is.EqualTo(SearchPaths.PathComparer));
            Assert.That(loadedNullProbes.NonRepositoryProbes, Is.Not.Null);
            Assert.That(loadedNullProbes.NonRepositoryProbes, Is.Empty);
            Assert.That(loadedNullProbes.NonRepositoryProbes.Comparer, Is.EqualTo(SearchPaths.PathComparer));
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<GitWizardReport>("{\"Repositories\":[]}"));
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<GitWizardReport>("{\"Repositories\":{\"/r\":{\"Submodules\":[]}}}"));
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<GitWizardReport>("{\"Repositories\":{\"/r\":{\"Worktrees\":123}}}"));
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<GitWizardReport>("{\"NonRepositoryProbes\":[]}"));
            Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<GitWizardReport>("{\"NonRepositoryProbes\":123}"));
        }
    }

    static string CreateRealRepo(string path)
    {
        Directory.CreateDirectory(path);
        Repository.Init(path);
        using var repo = new Repository(path);
        File.WriteAllText(Path.Combine(path, "README.md"), "init");
        Commands.Stage(repo, "README.md");
        repo.Commit("initial", Author, Author);
        return path;
    }

    static SortedDictionary<string, GitWizardRepository?> BuildChildMap(string prefix, bool isWorktree, params string[] names)
    {
        var map = new SortedDictionary<string, GitWizardRepository?>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            map[$"{prefix}/{name}"] = new GitWizardRepository($"{prefix}/{name}") { IsWorktree = isWorktree };
        }

        return map;
    }

    static GitWizardReport BuildInMemoryReport()
    {
        var submodules = BuildChildMap("/repos/RepoB", false, "subä", "subz", "suba", "SubB");
        submodules["/repos/RepoB/SubUninit"] = null;
        submodules["/repos/RepoB/SubB"]!.Submodules = BuildChildMap("/repos/RepoB/SubB", false, "nestedä", "nestedz", "nesteda", "NestedB");
        var repoB = new GitWizardRepository("/repos/RepoB") { Submodules = submodules };
        WorktreesProperty.SetValue(repoB, BuildChildMap("/worktrees", true, "wtä", "wtz", "wta", "WtB"),
            BindingFlags.NonPublic | BindingFlags.Instance, null, null, null);
        return new GitWizardReport
        {
            Repositories = { ["/repos/repoä"] = new("/repos/repoä"), ["/repos/repoz"] = new("/repos/repoz"), ["/repos/repoa"] = new("/repos/repoa"), ["/repos/RepoB"] = repoB },
            NonRepositoryProbes =
            {
                ["/probes/probeä"] = new NonRepositoryProbeEntry { PolicyVersion = NonRepositoryProbeEntry.CurrentPolicyVersion },
                ["/probes/probez"] = new NonRepositoryProbeEntry { PolicyVersion = NonRepositoryProbeEntry.CurrentPolicyVersion },
                ["/probes/probea"] = new NonRepositoryProbeEntry { PolicyVersion = NonRepositoryProbeEntry.CurrentPolicyVersion },
                ["/probes/ProbeB"] = new NonRepositoryProbeEntry { PolicyVersion = NonRepositoryProbeEntry.CurrentPolicyVersion },
            },
        };
    }

    static void AssertRealGitParity(GitWizardReport generated, GitWizardReport loaded, string[] expectedRepos, string repoB)
    {
        var genRepo = generated.Repositories[repoB];
        var loadRepo = loaded.Repositories[repoB];
        var uninitKey = genRepo.Submodules!.Single(pair => pair.Value is null).Key;
        AssertDictionaryParity(generated.Repositories, loaded.Repositories, expectedRepos);
        AssertDictionaryParity(genRepo.Submodules!, loadRepo.Submodules, [.. genRepo.Submodules!.Keys]);
        AssertDictionaryParity(genRepo.Worktrees!, loadRepo.Worktrees, [.. genRepo.Worktrees!.Keys]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(genRepo.Submodules!, Has.Count.EqualTo(5));
            Assert.That(genRepo.Worktrees!, Has.Count.EqualTo(4));
            Assert.That(loadRepo.Submodules!.TryGetValue(uninitKey, out var uninitValue), Is.True);
            Assert.That(uninitValue, Is.Null);
        }
    }

    static void AssertInMemoryParity(GitWizardReport generated, GitWizardReport loaded)
    {
        var genRepo = generated.Repositories["/repos/RepoB"];
        var loadRepo = loaded.Repositories["/repos/RepoB"];
        AssertDictionaryParity(generated.Repositories, loaded.Repositories, ["/repos/RepoB", "/repos/repoa", "/repos/repoz", "/repos/repoä"]);
        AssertDictionaryParity(genRepo.Submodules!, loadRepo.Submodules,
            ["/repos/RepoB/SubB", "/repos/RepoB/SubUninit", "/repos/RepoB/suba", "/repos/RepoB/subz", "/repos/RepoB/subä"]);
        AssertDictionaryParity(genRepo.Submodules!["/repos/RepoB/SubB"]!.Submodules!, loadRepo.Submodules!["/repos/RepoB/SubB"]!.Submodules,
            ["/repos/RepoB/SubB/NestedB", "/repos/RepoB/SubB/nesteda", "/repos/RepoB/SubB/nestedz", "/repos/RepoB/SubB/nestedä"]);
        AssertDictionaryParity(genRepo.Worktrees!, loadRepo.Worktrees, ["/worktrees/WtB", "/worktrees/wta", "/worktrees/wtz", "/worktrees/wtä"]);
        AssertNonRepositoryProbesParity(generated.NonRepositoryProbes, loaded.NonRepositoryProbes);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loadRepo.Submodules!.TryGetValue("/repos/RepoB/SubUninit", out var uninit), Is.True);
            Assert.That(uninit, Is.Null);
        }
    }

    static void AssertNonRepositoryProbesParity(
        SortedDictionary<string, NonRepositoryProbeEntry> expected,
        SortedDictionary<string, NonRepositoryProbeEntry> actual)
    {
        var probeKey = expected.Keys.First();
        var flippedKey = ToggleLastSegmentCase(probeKey);
        var flippedMatches = SearchPaths.PathComparer.Equals(probeKey, flippedKey);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(expected.Comparer, Is.EqualTo(SearchPaths.PathComparer));
            Assert.That(actual.Comparer, Is.EqualTo(SearchPaths.PathComparer));
            Assert.That(actual.Keys, Is.EqualTo(expected.Keys));
            Assert.That(actual.ContainsKey(probeKey), Is.True);
            Assert.That(actual.TryGetValue(probeKey, out _), Is.True);
            Assert.That(actual.ContainsKey(flippedKey), Is.EqualTo(flippedMatches));
            Assert.That(actual.TryGetValue(flippedKey, out _), Is.EqualTo(flippedMatches));
        }
    }

    static void AssertDictionaryParity<TValue>(SortedDictionary<string, TValue> expected, SortedDictionary<string, TValue>? actual, string[] expectedKeys)
    {
        Assert.That(actual, Is.Not.Null);
        var probeKey = expectedKeys[0];
        var flippedKey = ToggleLastSegmentCase(probeKey);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(expected.Comparer, Is.EqualTo(StringComparer.Ordinal));
            Assert.That(actual!.Comparer, Is.EqualTo(StringComparer.Ordinal));
            Assert.That(expected.Keys, Is.EqualTo(expectedKeys));
            Assert.That(actual.Keys, Is.EqualTo(expectedKeys));
            Assert.That(expected.ContainsKey(probeKey), Is.True);
            Assert.That(actual.ContainsKey(probeKey), Is.True);
            Assert.That(actual.TryGetValue(probeKey, out _), Is.True);
            Assert.That(expected.ContainsKey(flippedKey), Is.False);
            Assert.That(actual.ContainsKey(flippedKey), Is.False);
        }
    }

    static void AssertJsonKeyOrderMatches(string originalJson, string resavedJson, string repoKey)
    {
        var origRoot = JsonNode.Parse(originalJson)!;
        var savedRoot = JsonNode.Parse(resavedJson)!;
        var origRepos = origRoot["Repositories"]!.AsObject();
        var savedRepos = savedRoot["Repositories"]!.AsObject();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(savedRepos.Select(p => p.Key), Is.EqualTo(origRepos.Select(p => p.Key)));
            Assert.That(savedRepos[repoKey]!["Submodules"]!.AsObject().Select(p => p.Key), Is.EqualTo(origRepos[repoKey]!["Submodules"]!.AsObject().Select(p => p.Key)));
            Assert.That(savedRepos[repoKey]!["Worktrees"]!.AsObject().Select(p => p.Key), Is.EqualTo(origRepos[repoKey]!["Worktrees"]!.AsObject().Select(p => p.Key)));
            Assert.That(savedRoot["NonRepositoryProbes"]!.AsObject().Select(p => p.Key),
                Is.EqualTo(origRoot["NonRepositoryProbes"]!.AsObject().Select(p => p.Key)));
        }
    }

    [Test]
    public void PathSets_Deserialized_AreOrdinalRegardlessOfCurrentCulture()
    {
        // U+00AD (soft hyphen) is ignorable to culture comparison, so a culture-aware set would
        // collapse these two distinct directory names; "a" < "B" in culture order, "B" < "a" ordinal.
        string[] paths = ["b", "B", "a", "foo\u00ADbar", "foobar", "\u00E4", "z"];
        var json = JsonSerializer.Serialize(new { SearchPaths = paths, IgnoredPaths = paths });
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("sv-SE");
            var report = JsonSerializer.Deserialize<GitWizardReport>(json)!;
            var configuration = JsonSerializer.Deserialize<GitWizardConfiguration>(json)!;
            var created = new GitWizardReport();
            string[] expected = [.. paths.Order(StringComparer.Ordinal)];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(report.SearchPaths, Is.EqualTo(expected), "report SearchPaths");
                Assert.That(report.IgnoredPaths, Is.EqualTo(expected), "report IgnoredPaths");
                Assert.That(configuration.SearchPaths, Is.EqualTo(expected), "configuration SearchPaths");
                Assert.That(configuration.IgnoredPaths, Is.EqualTo(expected), "configuration IgnoredPaths");
                Assert.That(created.SearchPaths.Comparer, Is.SameAs(StringComparer.Ordinal));
                Assert.That(created.IgnoredPaths.Comparer, Is.SameAs(StringComparer.Ordinal));
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    static string ToggleLastSegmentCase(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var chars = path.ToCharArray();
        for (var i = trimmed.LastIndexOfAny(['/', '\\']) + 1; i < trimmed.Length; i++)
        {
            if (char.IsAsciiLetter(chars[i]))
            {
                chars[i] = char.IsAsciiLetterLower(chars[i]) ? char.ToUpperInvariant(chars[i]) : char.ToLowerInvariant(chars[i]);
                return new string(chars);
            }
        }

        throw new InvalidOperationException($"No ASCII letter found in last segment of '{path}'.");
    }
}

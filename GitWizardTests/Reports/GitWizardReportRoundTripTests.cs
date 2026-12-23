using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

[TestFixture, NonParallelizable]
public class GitWizardReportRoundTripTests
{
    static readonly HashSet<(Type DeclaringType, string PropertyName)> DeliberatelyNonPersistedProperties =
    [
        (typeof(GitWizardReport), nameof(GitWizardReport.DiscoveryInventory)),
        (typeof(GitWizardReport), nameof(GitWizardReport.DiscoveryIndex)),
        (typeof(GitWizardRepository), nameof(GitWizardRepository.IsRefreshing)),
        (typeof(GitWizardRepository), nameof(GitWizardRepository.RenameRemotes)),
        (typeof(GitWizardRepository), nameof(GitWizardRepository.HasComputedSizeOnDisk)),
        (typeof(GitWizardRepository), nameof(GitWizardRepository.IsStale)),
        // Computed from the persisted RefreshError on every read.
        (typeof(GitWizardRepository), nameof(GitWizardRepository.HasStatusError)),
    ];

    static readonly HashSet<(Type DeclaringType, string PropertyName)> DerivedPersistedProperties =
    [
        (typeof(GitWizardRepository), nameof(GitWizardRepository.IsPublishReady)),
    ];

    LocalFilesSandbox? _sandbox;

    static GitWizardReport? LoadSync() => GitWizardReport.GetCachedReport();

    [SetUp]
    public void SetUp() => _sandbox = new LocalFilesSandbox();

    [TearDown]
    public void TearDown()
    {
        _sandbox?.Dispose();
        _sandbox = null;
    }

    [TestCase(false, TestName = "CachedReport_RoundTripsEveryPersistedPropertyAcrossGraph_Sync")]
    [TestCase(true, TestName = "CachedReport_RoundTripsEveryPersistedPropertyAcrossGraph_Async")]
    public async Task CachedReport_RoundTripsEveryPersistedPropertyAcrossGraph(bool asyncLoad)
    {
        await using var report = BuildSeedReport();
        PopulateAllPersistedProperties(report, repositoryDepth: 0, new HashSet<object>(ReferenceEqualityComparer.Instance));
        SetProperty(report.Repositories["/repos/full"], nameof(GitWizardRepository.IsRefreshing), true);
        AddPublishReadyRepository(report);

        var cachedPath = GitWizardReport.GetCachedReportPath();
        await report.SaveAsync(cachedPath);
        var originalJson = await File.ReadAllTextAsync(cachedPath);
        var legacyJson = JsonNode.Parse(originalJson)!;
        legacyJson["Repositories"]!["/repos/full"]![nameof(GitWizardRepository.RemoteUrls)] = new JsonArray(
            "https://user:token@example.com/repo",
            "git+https::https://user:token@example.com/repo",
            "git@example.com:repo");
        legacyJson["Repositories"]!["/repos/publish-ready"]![nameof(GitWizardRepository.RemoteUrls)] = null;
        legacyJson["Repositories"]!["/repos/publish-ready"]![nameof(GitWizardRepository.SubmoduleHealth)] = null;
        await File.WriteAllTextAsync(cachedPath, legacyJson.ToJsonString());

        TestUtilities.ResetStaticCaches();
        await using var loaded = asyncLoad ? await GitWizardReport.GetCachedReportAsync() : LoadSync();
        Assert.That(loaded, Is.Not.Null);

        var resavedPath = Path.Combine(_sandbox!.Path, "resaved.json");
        await loaded!.SaveAsync(resavedPath);
        var reloadedJson = await File.ReadAllTextAsync(resavedPath);

        var jsonDifferences = new List<string>();
        CompareJsonNodes("$", JsonNode.Parse(originalJson), JsonNode.Parse(reloadedJson), jsonDifferences);
        var propertyDifferences = new List<string>();
        ComparePersistedObjects("$", report, loaded, propertyDifferences);

        using (Assert.EnterMultipleScope())
        {
            AssertNonPersistedAllowlistMatchesAttributes();
            Assert.That(jsonDifferences, Is.Empty, "Saved JSON differed after reload:\n" + string.Join('\n', jsonDifferences));
            Assert.That(propertyDifferences, Is.Empty, "Persisted properties differed after reload:\n" + string.Join('\n', propertyDifferences));
            Assert.That(originalJson, Does.Not.Contain($"\"{nameof(GitWizardRepository.IsRefreshing)}\""));
            Assert.That(originalJson, Does.Not.Contain($"\"{nameof(GitWizardRepository.RenameRemotes)}\""));
            Assert.That(originalJson, Does.Not.Contain($"\"{nameof(GitWizardRepository.HasComputedSizeOnDisk)}\""));
            Assert.That(originalJson, Does.Not.Contain($"\"{nameof(GitWizardReport.DiscoveryInventory)}\""));
            Assert.That(originalJson, Does.Not.Contain($"\"{nameof(GitWizardReport.DiscoveryIndex)}\""));
            Assert.That(loaded.Repositories["/repos/full"].IsRefreshing, Is.False);
            Assert.That(loaded.Repositories["/repos/full"].HasComputedSizeOnDisk, Is.True);
            Assert.That(loaded.Repositories["/repos/full"].IsPublishReady, Is.False);
            Assert.That(loaded.Repositories["/repos/full"].AuthorEmails!.Contains("AUTHOR@example.com"), Is.True);
            Assert.That(loaded.Repositories["/repos/full"].SubmoduleHealth.ContainsKey("EXTERNAL/lib"), Is.True);
            Assert.That(loaded.Repositories["/repos/publish-ready"].IsPublishReady, Is.True);
            Assert.That(loaded.Repositories["/repos/full"].Submodules!.TryGetValue("/repos/full/sub-uninit", out var uninit), Is.True);
            Assert.That(uninit, Is.Null);
        }
    }

    static void AssertNonPersistedAllowlistMatchesAttributes()
    {
        var missing = DeliberatelyNonPersistedProperties
            .Where(item =>
            {
                var property = item.DeclaringType.GetProperty(item.PropertyName, BindingFlags.Public | BindingFlags.Instance);
                return property is null || !HasAlwaysJsonIgnore(property);
            })
            .Select(item => $"{item.DeclaringType.Name}.{item.PropertyName}")
            .ToList();

        Assert.That(missing, Is.Empty,
            "Deliberately non-persisted properties must carry [JsonIgnore]: " + string.Join(", ", missing));
    }

    static GitWizardReport BuildSeedReport()
    {
        var report = new GitWizardReport
        {
            SchemaVersion = GitWizardReport.CurrentSchemaVersion,
            Run = new ReportRunSummary { Warnings = ["sample warning"] },
        };
        report.NonRepositoryProbes["/repos/probe"] = new NonRepositoryProbeEntry
        {
            PolicyVersion = NonRepositoryProbeEntry.CurrentPolicyVersion,
        };

        var primary = BuildSeedRepository("/repos/full");
        primary.Submodules = new SortedDictionary<string, GitWizardRepository?>(StringComparer.Ordinal)
        {
            ["/repos/full/sub"] = BuildSeedRepository("/repos/full/sub"),
            ["/repos/full/sub-uninit"] = null,
        };
        SetProperty(primary, nameof(GitWizardRepository.Worktrees),
            new SortedDictionary<string, GitWizardRepository?>(StringComparer.Ordinal)
            {
                ["/repos/full-wt"] = BuildSeedRepository("/repos/full-wt"),
            });
        report.Repositories["/repos/full"] = primary;
        primary.RemoteUrls.AddRange(["https://example.com/repo", "git+https::https://example.com/repo", "git@example.com:repo"]);
        return report;
    }

    static GitWizardRepository BuildSeedRepository(string workingDirectory)
    {
        var repository = new GitWizardRepository(workingDirectory)
        {
            AuthorEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "author@example.com" },
            Branches = [new BranchInfo()],
            BranchDivergenceCache = [new BranchDivergenceCacheEntry()],
        };
        SetProperty(repository, nameof(GitWizardRepository.RecentCommits), new List<GitWizardCommitInfo> { new() });
        repository.SubmoduleHealth["external/lib"] = new SubmoduleHealthInfo();
        repository.SubmoduleHealth["external/\u00e9"] = new SubmoduleHealthInfo();
        repository.SubmoduleHealth["external/e\u0301"] = new SubmoduleHealthInfo();
        return repository;
    }

    static void AddPublishReadyRepository(GitWizardReport report)
    {
        var ready = new GitWizardRepository("/repos/publish-ready")
        {
            CurrentBranch = "main",
            HasPendingChanges = false,
            BehindRemoteCount = 0,
        };
        SetProperty(ready, nameof(GitWizardRepository.DefaultBranch), "main");
        SetProperty(ready, nameof(GitWizardRepository.RemoteDefaultBranch), "main");
        SetProperty(ready, nameof(GitWizardRepository.ContainsRemoteDefaultBranch), true);
        SetProperty(ready, nameof(GitWizardRepository.IsHeadOnRemote), true);
        report.Repositories["/repos/publish-ready"] = ready;
    }

    static void PopulateAllPersistedProperties(object instance, int repositoryDepth, HashSet<object> visited)
    {
        if (!visited.Add(instance))
        {
            return;
        }

        var type = instance.GetType();
        var nextDepth = type == typeof(GitWizardRepository) ? repositoryDepth + 1 : repositoryDepth;
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0)
            {
                continue;
            }

            if (HasAlwaysJsonIgnore(property))
            {
                Assert.That(DeliberatelyNonPersistedProperties.Contains((type, property.Name)), Is.True,
                    $"Unexpected [JsonIgnore] property {type.Name}.{property.Name}; add it explicitly with rationale.");
                continue;
            }

            if (property.GetSetMethod(nonPublic: true) is null)
            {
                Assert.That(DerivedPersistedProperties.Contains((type, property.Name)), Is.True,
                    $"Unexpected getter-only persisted property {type.Name}.{property.Name}.");
                continue;
            }

            if (repositoryDepth > 0 && property.PropertyType == typeof(SortedDictionary<string, GitWizardRepository?>))
            {
                continue;
            }

            var value = property.GetValue(instance);
            if (IsDefaultOrEmpty(value, property.PropertyType))
            {
                value = CreateNonDefaultValue(property.PropertyType, property.Name);
                property.SetValue(instance, value);
            }

            RecurseNestedValues(value, nextDepth, visited);
        }
    }

    static void RecurseNestedValues(object? value, int repositoryDepth, HashSet<object> visited)
    {
        if (value is null || IsScalarType(value.GetType()))
        {
            return;
        }

        if (value is IDictionary dictionary)
        {
            foreach (DictionaryEntry entry in dictionary)
            {
                RecurseNestedValues(entry.Value, repositoryDepth, visited);
            }

            return;
        }

        if (value is IEnumerable enumerable)
        {
            foreach (var item in enumerable)
            {
                RecurseNestedValues(item, repositoryDepth, visited);
            }

            return;
        }

        PopulateAllPersistedProperties(value, repositoryDepth, visited);
    }

    static object CreateNonDefaultValue(Type type, string propertyName)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        if (underlying.IsEnum)
        {
            return Enum.GetValues(underlying).Cast<object>()
                .First(candidate => Convert.ToInt64(candidate, CultureInfo.InvariantCulture) != 0);
        }

        return underlying switch
        {
            _ when underlying == typeof(string) => $"non-default-{propertyName}",
            _ when underlying == typeof(bool) => true,
            _ when underlying == typeof(int) => 42,
            _ when underlying == typeof(long) => 4200L,
            _ when underlying == typeof(double) => 3.5,
            _ when underlying == typeof(DateTimeOffset) => FixedTime.Offset,
            _ when underlying == typeof(List<string>) => new List<string> { $"item-{propertyName}" },
            _ when underlying == typeof(HashSet<string>) => new HashSet<string>(StringComparer.Ordinal) { $"item-{propertyName}" },
            _ when underlying == typeof(SortedSet<string>) => new SortedSet<string>(StringComparer.Ordinal) { $"item-{propertyName}" },
            _ when underlying == typeof(string[]) => new[] { $"item-{propertyName}" },
            _ => throw new AssertionException(
                $"Add non-default sample construction for newly added persisted property '{propertyName}' of type '{type.FullName}'."),
        };
    }

    static void ComparePersistedObjects(string path, object? expected, object? actual, List<string> differences)
    {
        if (ReferenceEquals(expected, actual))
        {
            return;
        }

        if (expected is null || actual is null)
        {
            differences.Add($"{path}: expected {FormatValue(expected)}, actual {FormatValue(actual)}");
            return;
        }

        var type = expected.GetType();
        if (IsScalarType(type))
        {
            if (!Equals(expected, actual))
            {
                differences.Add($"{path}: expected {FormatValue(expected)}, actual {FormatValue(actual)}");
            }

            return;
        }

        if (expected is IDictionary expectedDictionary && actual is IDictionary actualDictionary)
        {
            CompareDictionaries(path, expectedDictionary, actualDictionary, differences);
            return;
        }

        if (expected is IEnumerable expectedItems && actual is IEnumerable actualItems)
        {
            CompareSequences(path, expectedItems, actualItems, differences);
            return;
        }

        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length > 0 || HasAlwaysJsonIgnore(property))
            {
                continue;
            }

            ComparePersistedObjects($"{path}.{property.Name}", property.GetValue(expected), property.GetValue(actual), differences);
        }
    }

    static void CompareDictionaries(string path, IDictionary expected, IDictionary actual, List<string> differences)
    {
        foreach (var key in expected.Keys.Cast<object>().Union(actual.Keys.Cast<object>()))
        {
            var entryPath = $"{path}[{key}]";
            if (!expected.Contains(key))
            {
                differences.Add($"{entryPath}: unexpected extra key");
            }
            else if (!actual.Contains(key))
            {
                differences.Add($"{entryPath}: missing key after reload");
            }
            else
            {
                ComparePersistedObjects(entryPath, expected[key], actual[key], differences);
            }
        }
    }

    static void CompareSequences(string path, IEnumerable expected, IEnumerable actual, List<string> differences)
    {
        var expectedList = expected.Cast<object?>().ToList();
        var actualList = actual.Cast<object?>().ToList();
        if (expectedList.Count != actualList.Count)
        {
            differences.Add($"{path}: expected {expectedList.Count} item(s), actual {actualList.Count}");
            return;
        }

        for (var index = 0; index < expectedList.Count; index++)
        {
            ComparePersistedObjects($"{path}[{index}]", expectedList[index], actualList[index], differences);
        }
    }

    static void CompareJsonNodes(string path, JsonNode? expected, JsonNode? actual, List<string> differences)
    {
        if (expected is null && actual is null)
        {
            return;
        }

        if (expected is null || actual is null)
        {
            differences.Add($"{path}: expected {expected?.ToJsonString() ?? "null"}, actual {actual?.ToJsonString() ?? "null"}");
            return;
        }

        if (expected is JsonObject expectedObject && actual is JsonObject actualObject)
        {
            CompareJsonObjects(path, expectedObject, actualObject, differences);
            return;
        }

        if (expected is JsonArray expectedArray && actual is JsonArray actualArray)
        {
            CompareJsonArrays(path, expectedArray, actualArray, differences);
            return;
        }

        if (!JsonNode.DeepEquals(expected, actual))
        {
            differences.Add($"{path}: expected {expected.ToJsonString()}, actual {actual.ToJsonString()}");
        }
    }

    static void CompareJsonObjects(string path, JsonObject expected, JsonObject actual, List<string> differences)
    {
        foreach (var key in expected.Select(pair => pair.Key).Union(actual.Select(pair => pair.Key), StringComparer.Ordinal))
        {
            var propertyPath = $"{path}.{key}";
            if (!expected.ContainsKey(key))
            {
                differences.Add($"{propertyPath}: extra property in reloaded JSON ({actual[key]?.ToJsonString() ?? "null"})");
            }
            else if (!actual.ContainsKey(key))
            {
                differences.Add($"{propertyPath}: missing property after reload (expected {expected[key]?.ToJsonString() ?? "null"})");
            }
            else
            {
                CompareJsonNodes(propertyPath, expected[key], actual[key], differences);
            }
        }
    }

    static void CompareJsonArrays(string path, JsonArray expected, JsonArray actual, List<string> differences)
    {
        if (expected.Count != actual.Count)
        {
            differences.Add($"{path}: expected {expected.Count} element(s), actual {actual.Count}");
            return;
        }

        for (var index = 0; index < expected.Count; index++)
        {
            CompareJsonNodes($"{path}[{index}]", expected[index], actual[index], differences);
        }
    }

    static bool HasAlwaysJsonIgnore(PropertyInfo property) =>
        property.GetCustomAttribute<JsonIgnoreAttribute>() is { Condition: JsonIgnoreCondition.Always };

    static bool IsScalarType(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        return underlying.IsPrimitive || underlying.IsEnum || underlying == typeof(string)
            || underlying == typeof(decimal) || underlying == typeof(DateTimeOffset);
    }

    static bool IsDefaultOrEmpty(object? value, Type type) =>
        value switch
        {
            null => true,
            string text => text.Length == 0,
            ICollection<string> strings => strings.Count == 0,
            ICollection collection => collection.Count == 0,
            _ => (Nullable.GetUnderlyingType(type) ?? type) is { IsValueType: true } underlying
                 && Equals(value, Activator.CreateInstance(underlying)),
        };

    static void SetProperty(object target, string propertyName, object? value) =>
        target.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance)!
            .SetValue(target, value);

    static string FormatValue(object? value) => value is null ? "null" : JsonSerializer.Serialize(value);
}

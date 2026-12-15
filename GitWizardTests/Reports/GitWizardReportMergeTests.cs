using System.Text.Json;
using System.Text.Json.Nodes;
using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

/// <summary>
/// Tests for the single-repo merge refresh used by the CLI <c>-merge</c> flag
/// (issue #42): read the existing report at the save path, upsert the supplied
/// repos, leave all other entries intact, stamp the schema version, write
/// atomically.
/// </summary>
[NonParallelizable]
public class GitWizardReportMergeTests
{
    [Test]
    public async Task Merge_InsertsNewEntry_WhenFileDoesNotExist()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        using var dir = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(dir.Path, "report.json");
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();

        var merged = await GitWizardReport.MergeIntoFileAsync(savePath, configuration,
            new List<string> { repo.Path });

        Assert.That(File.Exists(savePath), Is.True);
        var mergedContainsRepository = merged.Repositories.ContainsKey(repo.Path);
        Assert.That(mergedContainsRepository, Is.True);

        var onDisk = JsonSerializer.Deserialize<GitWizardReport>(await File.ReadAllTextAsync(savePath));
        Assert.That(onDisk!.Repositories.ContainsKey(repo.Path), Is.True);
    }

    [Test]
    public async Task Merge_PreservesExistingEntries()
    {
        using var newRepo = TempRepoFixture.CreateWithInitialCommit();
        using var dir = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(dir.Path, "report.json");
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();

        // Seed an existing report containing an unrelated entry that the merge
        // must leave intact.
        const string existingPath = "/some/other/repo";
        var existing = new GitWizardReport();
        existing.Repositories[existingPath] = new GitWizardRepository(existingPath)
        {
            RefreshError = "sentinel-marker"
        };
        await existing.SaveAsync(savePath);

        var merged = await GitWizardReport.MergeIntoFileAsync(savePath, configuration,
            new List<string> { newRepo.Path });

        Assert.That(merged.Repositories.ContainsKey(existingPath), Is.True,
                "merge must preserve the pre-existing entry");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(merged.Repositories[existingPath].RefreshError, Is.EqualTo("sentinel-marker"));
            Assert.That(merged.Repositories.ContainsKey(newRepo.Path), Is.True,
                "merge must insert the new entry");
        }

        var onDisk = JsonSerializer.Deserialize<GitWizardReport>(await File.ReadAllTextAsync(savePath));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(onDisk!.Repositories.ContainsKey(existingPath), Is.True);
            Assert.That(onDisk.Repositories.ContainsKey(newRepo.Path), Is.True);
        }
    }

    [Test]
    public async Task Merge_UpdatesExistingTargetEntry()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        using var dir = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(dir.Path, "report.json");
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();

        // Seed a stale entry for the target repo path that should be replaced by
        // a fresh refresh.
        var existing = new GitWizardReport();
        existing.Repositories[repo.Path] = new GitWizardRepository(repo.Path)
        {
            RefreshError = "stale-placeholder-error"
        };
        await existing.SaveAsync(savePath);

        var merged = await GitWizardReport.MergeIntoFileAsync(savePath, configuration,
            new List<string> { repo.Path });

        Assert.That(merged.Repositories.ContainsKey(repo.Path), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(merged.Repositories[repo.Path].RefreshError,
                Is.Not.EqualTo("stale-placeholder-error"),
                "merge must refresh (replace) the target entry, not keep the stale one");
            // A freshly-refreshed valid repo has its CurrentBranch populated.
            Assert.That(merged.Repositories[repo.Path].CurrentBranch, Is.Not.Null,
                "the target entry should reflect a real refresh");
        }
    }

    [Test]
    public async Task Merge_FailingTarget_PersistsProbeMemory()
    {
        using var candidate = new TempDirectory("gw-merge-junk-");
        using var directory = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(directory.Path, "report.json");
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();

        var merged = await GitWizardReport.MergeIntoFileAsync(savePath, configuration, [candidate.Path]);

        var key = GitWizardApi.NormalizePath(candidate.Path);
        var onDisk = JsonSerializer.Deserialize<GitWizardReport>(await File.ReadAllTextAsync(savePath));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(merged.NonRepositoryProbes.ContainsKey(key), Is.True);
            Assert.That(onDisk!.NonRepositoryProbes.ContainsKey(key), Is.True);
        }
    }

    [Test]
    public async Task Merge_ProbesAtCapacity_EvictsLeastRecentlyUsedAndKeepsUnrelatedRepositories()
    {
        using var candidate = new TempDirectory("gw-merge-capacity-");
        using var directory = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(directory.Path, "report.json");
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var oldestUse = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var existing = new GitWizardReport();
        existing.Repositories["/unrelated/repository"] = new GitWizardRepository("/unrelated/repository");
        for (var index = 0; index < NonRepositoryProbeCache.DefaultCapacity; index++)
        {
            existing.NonRepositoryProbes[$"/persisted/junk-{index:D4}"] = new NonRepositoryProbeEntry
            {
                LastUsedUtc = oldestUse.AddMinutes(index),
            };
        }

        await existing.SaveAsync(savePath);

        await GitWizardReport.MergeIntoFileAsync(savePath, configuration, [candidate.Path]);

        var onDisk = JsonSerializer.Deserialize<GitWizardReport>(await File.ReadAllTextAsync(savePath))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(onDisk.NonRepositoryProbes, Has.Count.EqualTo(NonRepositoryProbeCache.DefaultCapacity));
            Assert.That(onDisk.NonRepositoryProbes.ContainsKey(GitWizardApi.NormalizePath(candidate.Path)), Is.True);
            Assert.That(onDisk.NonRepositoryProbes.ContainsKey("/persisted/junk-0000"), Is.False);
            Assert.That(onDisk.NonRepositoryProbes.ContainsKey("/persisted/junk-0001"), Is.True);
            Assert.That(onDisk.Repositories.ContainsKey("/unrelated/repository"), Is.True);
        }
    }

    [Test]
    public async Task Merge_ValidTarget_RemovesOnlyItsStaleProbeMemory()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using var directory = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(directory.Path, "report.json");
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var targetKey = GitWizardApi.NormalizePath(fixture.Path);
        const string unrelatedKey = "/unrelated/junk";
        var existing = new GitWizardReport();
        existing.NonRepositoryProbes[targetKey] = new NonRepositoryProbeEntry
        {
            LastWriteTimeUtc = new DateTimeOffset(Directory.GetLastWriteTimeUtc(fixture.Path), TimeSpan.Zero),
            LastUsedUtc = new DateTimeOffset(2026, 10, 31, 12, 0, 0, TimeSpan.Zero),
        };
        existing.NonRepositoryProbes[unrelatedKey] = new NonRepositoryProbeEntry();
        await existing.SaveAsync(savePath);

        var merged = await GitWizardReport.MergeIntoFileAsync(savePath, configuration, [fixture.Path]);

        var onDisk = JsonSerializer.Deserialize<GitWizardReport>(await File.ReadAllTextAsync(savePath));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(merged.NonRepositoryProbes.ContainsKey(targetKey), Is.False);
            Assert.That(onDisk!.NonRepositoryProbes.ContainsKey(targetKey), Is.False);
            Assert.That(onDisk.NonRepositoryProbes.ContainsKey(unrelatedKey), Is.True);
        }
    }

    [Test]
    public async Task Merge_StampsCurrentSchemaVersion()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        using var dir = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(dir.Path, "report.json");
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();

        // Seed an existing report carrying a stale schema version.
        var existing = new GitWizardReport { SchemaVersion = "1.0" };
        // Save() restamps to current, so write raw JSON with the stale version to
        // exercise the merge's own stamping.
        await File.WriteAllTextAsync(savePath, JsonSerializer.Serialize(existing));

        var merged = await GitWizardReport.MergeIntoFileAsync(savePath, configuration,
            new List<string> { repo.Path });

        Assert.That(merged.SchemaVersion, Is.EqualTo(GitWizardReport.CurrentSchemaVersion));

        var onDisk = JsonSerializer.Deserialize<GitWizardReport>(await File.ReadAllTextAsync(savePath));
        Assert.That(onDisk!.SchemaVersion, Is.EqualTo(GitWizardReport.CurrentSchemaVersion));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Merge_CorruptExistingFile_StartsFresh_AndStillWritesTarget(bool hasTargetRepo)
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        using var dir = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(dir.Path, "report.json");
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();

        // Existing file is not valid report JSON: merge should fall back to an empty
        // report rather than abort, and still write the refreshed target.
        await File.WriteAllTextAsync(savePath, "{ this is not valid json ]");

        var targetPaths = hasTargetRepo ? new List<string> { repo.Path } : new List<string>();
        var merged = await GitWizardReport.MergeIntoFileAsync(savePath, configuration, targetPaths);

        if (hasTargetRepo)
        {
            Assert.That(merged.Repositories.ContainsKey(repo.Path), Is.True);
            var onDisk = JsonSerializer.Deserialize<GitWizardReport>(await File.ReadAllTextAsync(savePath));
            Assert.That(onDisk!.Repositories.ContainsKey(repo.Path), Is.True);
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(merged.Repositories, Is.Empty);
                Assert.That(File.Exists(savePath), Is.True);
            }
        }
    }

    [Test]
    public async Task Merge_ExistingFileWithNoRepositories_AddsRepositoriesNode()
    {
        using var dir = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(dir.Path, "report.json");
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();
        var existing = new JsonObject { ["SchemaVersion"] = "1.0" };
        await File.WriteAllTextAsync(savePath, existing.ToJsonString());

        await GitWizardReport.MergeIntoFileAsync(savePath, configuration, new List<string>());
        var onDisk = JsonNode.Parse(await File.ReadAllTextAsync(savePath))!.AsObject();
        Assert.That(onDisk.ContainsKey("Repositories"), Is.True);
        var repositoriesNode = onDisk["Repositories"];
        Assert.That(repositoriesNode, Is.InstanceOf<JsonObject>());
    }

    [Test]
    public async Task Merge_CreatesParentDirectory_WhenMissing()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        using var subDir = new TempDirectory("gw-merge-dir-");
        var savePath = Path.Combine(subDir.Path, "nested", "report.json");
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();

        var merged = await GitWizardReport.MergeIntoFileAsync(savePath, configuration,
            new List<string> { repo.Path });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(savePath), Is.True,
                    "the atomic writer must create missing parent directories");
            Assert.That(merged.Repositories.ContainsKey(repo.Path), Is.True);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Merge_EmptyPaths_DoesNotThrow_AndStampsSchema(bool existingFile)
    {
        using var dir = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(dir.Path, "report.json");
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();

        const string existingPath = "/keep/me";
        if (existingFile)
        {
            var existing = new GitWizardReport();
            existing.Repositories[existingPath] = new GitWizardRepository(existingPath);
            await existing.SaveAsync(savePath);
        }

        var merged = await GitWizardReport.MergeIntoFileAsync(savePath, configuration,
            new List<string>());

        if (existingFile)
        {
            Assert.That(merged.Repositories.ContainsKey(existingPath), Is.True);
        }

        Assert.That(merged.SchemaVersion, Is.EqualTo(GitWizardReport.CurrentSchemaVersion));

        var onDisk = JsonSerializer.Deserialize<GitWizardReport>(await File.ReadAllTextAsync(savePath));
        Assert.That(onDisk!.SchemaVersion, Is.EqualTo(GitWizardReport.CurrentSchemaVersion));
    }

    [Test]
    public async Task Merge_PreservesPrivateSetFields_OnUntouchedEntries()
    {
        // Regression for the #42 fidelity flaw: the original merge deserialized the whole report
        // into GitWizardReport and re-serialized it, which dropped `private set` fields (e.g.
        // CurrentBranch) on UNTOUCHED entries - System.Text.Json won't populate private setters on
        // read, so they round-tripped to null and were omitted on write. The DOM-level merge keeps
        // untouched entries as their original JsonNode, so such fields must survive verbatim.
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        using var dir = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(dir.Path, "report.json");
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();

        // Seed a raw report whose untouched entry carries CurrentBranch (a private-set field).
        // Writing raw JSON (not via GitWizardRepository, whose CurrentBranch can't be set in an
        // object initializer) is exactly the shape a real prior full-scan report has on disk.
        const string preservedPath = "/preserved/other-repo";
        var seed = new JsonObject
        {
            ["SchemaVersion"] = "2.0",
            ["Repositories"] = new JsonObject
            {
                [preservedPath] = new JsonObject
                {
                    ["Path"] = preservedPath,
                    ["CurrentBranch"] = "preserved-branch",
                    ["RemoteUrls"] = new JsonArray(
                        "https://user:token@host/x",
                        "git+https::https://user:token@host/x",
                        "::unchanged",
                        "git@host:x"),
                },
            },
        };
        await File.WriteAllTextAsync(savePath, seed.ToJsonString());

        await GitWizardReport.MergeIntoFileAsync(savePath, configuration,
            new List<string> { repo.Path });

        // Assert against the ON-DISK json (the #42 contract surface), not the returned object.
        var root = JsonNode.Parse(await File.ReadAllTextAsync(savePath))!.AsObject();
        var repositories = root["Repositories"]!.AsObject();
        Assert.That(repositories.ContainsKey(preservedPath), Is.True,
                "the untouched entry must remain after the merge");
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)repositories[preservedPath]!["CurrentBranch"],
                Is.EqualTo("preserved-branch"),
                "a private-set field on the untouched entry must survive the merge verbatim");
            Assert.That(repositories[preservedPath]!["RemoteUrls"]!.Deserialize<string[]>(),
                Is.EqualTo(["https://user:token@host/x", "git+https::https://user:token@host/x", "::unchanged", "git@host:x"]),
                "RemoteUrls on the untouched entry must survive the merge verbatim");
            // And the refreshed target still landed.
            Assert.That(repositories.ContainsKey(repo.Path), Is.True,
                "the refreshed target entry must be present");
        }
    }

    [Test]
    public async Task Merge_LargeExistingFile_ReadsCompletelyAndMerges()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        using var dir = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(dir.Path, "report.json");
        var configuration = GitWizardConfiguration.CreateDefaultConfiguration();

        // Seed a large report (> 100KB) with many repository entries
        var repositoriesNode = new JsonObject();
        for (var i = 0; i < 500; i++)
        {
            var path = $"/large/test/repository/path/number/{i:D4}";
            repositoriesNode[path] = new JsonObject
            {
                ["Path"] = path,
                ["WorkingDirectory"] = path,
                ["RemoteUrls"] = new JsonArray("https://example.com/repo/" + i),
                ["CurrentBranch"] = "main",
                ["Branches"] = new JsonArray(
                    new JsonObject { ["Name"] = "main", ["IsCurrent"] = true, ["IsTracking"] = true }
                )
            };
        }

        var seed = new JsonObject
        {
            ["SchemaVersion"] = GitWizardReport.CurrentSchemaVersion,
            ["Repositories"] = repositoriesNode
        };
        await File.WriteAllTextAsync(savePath, seed.ToJsonString());

        var merged = await GitWizardReport.MergeIntoFileAsync(savePath, configuration,
            new List<string> { repo.Path });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(merged.Repositories.ContainsKey(repo.Path), Is.True);
            Assert.That(merged.Repositories, Has.Count.EqualTo(501));
        }

        var onDisk = JsonNode.Parse(await File.ReadAllTextAsync(savePath))!.AsObject();
        var onDiskRepos = onDisk["Repositories"]!.AsObject();
        Assert.That(onDiskRepos, Has.Count.EqualTo(501));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(onDiskRepos.ContainsKey(repo.Path), Is.True);
            Assert.That(onDiskRepos.ContainsKey("/large/test/repository/path/number/0250"), Is.True);
        }
    }
}

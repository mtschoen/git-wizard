using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

[NonParallelizable]
public class GitWizardConfigurationTests
{
    LocalFilesSandbox? _sandbox;
    string? _tempRoot;

    [SetUp]
    public void SetUp()
    {

        // Redirect the data dir to a temp folder so GetGlobalConfigurationPath() resolves there,
        // NOT the real ~/.GitWizard. Without this, saving global configuration writes
        // "/global/test" to the user's real config.json (and the Get*GlobalConfiguration tests read
        // it). Mirrors the sibling classes (SettingsViewModelTests, AsyncFileIOTests,
        // GitWizardReportAdditionalTests). LocalFilesSandbox creates the temp dir, so it also
        // serves as _tempRoot for the explicit-path Save_* tests.
        _sandbox = new LocalFilesSandbox();
        _tempRoot = _sandbox.Path;
    }

    [TearDown]
    public void TearDown()
    {
        _sandbox?.Dispose();
        _sandbox = null;
    }

    [Test]
    public void CreateDefaultConfiguration_HasSearchPaths()
    {
        var config = GitWizardConfiguration.CreateDefaultConfiguration();
        Assert.That(config.SearchPaths, Has.Count.GreaterThan(0));
    }

    [Test]
    public void CreateDefaultConfiguration_HasIgnoredPaths_OnWindows()
    {
        var config = GitWizardConfiguration.CreateDefaultConfiguration();
        Assert.That(config, Is.Not.Null);
        // On Windows, default ignored paths include common dev directories
        Assert.That(config.IgnoredPaths, Is.Not.Null);
    }

    [Test]
    public void CreateDefaultConfiguration_SearchPath_ContainsHome_OnUnix()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix-only: Windows default search path is %USERPROFILE% (see Windows companion).");
        }

        var config = GitWizardConfiguration.CreateDefaultConfiguration();
        Assert.That(config.SearchPaths, Does.Contain("~"));
    }

    [Test]
    public void CreateDefaultConfiguration_SearchPath_ContainsUserProfile_OnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("Windows-only: Unix default search path is ~ (see Unix companion).");
        }

        var config = GitWizardConfiguration.CreateDefaultConfiguration();
        Assert.That(config.SearchPaths, Does.Contain("%USERPROFILE%"));
    }

    [Test]
    public async Task Save_WritesValidJson()
    {
        var config = new GitWizardConfiguration
        {
            SearchPaths = { "/custom/search" },
            ForkPath = "/usr/local/bin/fork"
        };
        var jsonPath = Path.Combine(_tempRoot!, "test_config.json");

        await config.SaveAsync(jsonPath);

        var json = await File.ReadAllTextAsync(jsonPath);
        Assert.That(json, Does.Contain("custom/search"));
    }

    public sealed record RoundTripCase(
        string Name,
        Action<GitWizardConfiguration> Configure,
        Func<GitWizardConfiguration, object?> Read,
        string ExpectedJsonKey,
        string? ExpectedJsonValue,
        object? ExpectedValue)
    {
        public override string ToString() => Name;
    }

    static IEnumerable<RoundTripCase> RoundTripCases()
    {
        yield return new RoundTripCase("ForkPath",
            config => config.ForkPath = "/custom/fork",
            config => config.ForkPath,
            "\"forkPath\"", null, "/custom/fork");
        yield return new RoundTripCase("SearchPaths",
            config => config.SearchPaths.Add("/path/one"),
            config => config.SearchPaths,
            "\"SearchPaths\"", null, new SortedSet<string>(StringComparer.Ordinal) { "/path/one" });
        yield return new RoundTripCase("IgnoredPaths",
            config => config.IgnoredPaths.Add("/ignored/one"),
            config => config.IgnoredPaths,
            "\"IgnoredPaths\"", null, new SortedSet<string>(StringComparer.Ordinal) { "/ignored/one" });
        yield return new RoundTripCase("SkipHiddenDirectoriesTrue",
            config => config.SkipHiddenDirectories = true,
            config => config.SkipHiddenDirectories,
            "\"skipHiddenDirectories\"", "true", true);
        yield return new RoundTripCase("SkipHiddenDirectoriesFalse",
            config => config.SkipHiddenDirectories = false,
            config => config.SkipHiddenDirectories,
            "\"skipHiddenDirectories\"", "false", false);
        yield return new RoundTripCase("IncludeTempDirectoriesTrue",
            config => config.IncludeTempDirectories = true,
            config => config.IncludeTempDirectories,
            "\"includeTempDirectories\"", "true", true);
        yield return new RoundTripCase("IncludeTempDirectoriesFalse",
            config => config.IncludeTempDirectories = false,
            config => config.IncludeTempDirectories,
            "\"includeTempDirectories\"", "false", false);
    }

    [TestCaseSource(nameof(RoundTripCases))]
    public async Task Save_RoundTripsProperty(RoundTripCase roundTripCase)
    {
        var config = new GitWizardConfiguration();
        roundTripCase.Configure(config);
        var jsonPath = Path.Combine(_tempRoot!, "round_trip.json");

        await config.SaveAsync(jsonPath);
        var json = await File.ReadAllTextAsync(jsonPath);
        var loaded = await GitWizardConfiguration.GetConfigurationAtPathAsync(jsonPath);

        Assert.That(loaded, Is.Not.Null, "GetConfigurationAtPath returned null for a saved configuration.");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(json, Does.Contain(roundTripCase.ExpectedJsonKey));
            if (roundTripCase.ExpectedJsonValue is not null)
            {
                Assert.That(json, Does.Contain(roundTripCase.ExpectedJsonValue));
            }

            Assert.That(roundTripCase.Read(loaded!), Is.EqualTo(roundTripCase.ExpectedValue));
        }
    }

    [Test]
    public async Task Save_OmitsNullProperties()
    {
        var config = new GitWizardConfiguration();
        var jsonPath = Path.Combine(_tempRoot!, "null_omission.json");

        await config.SaveAsync(jsonPath);

        var json = await File.ReadAllTextAsync(jsonPath);
        // DefaultIgnoreCondition = WhenWritingDefault omits null (the default for the
        // nullable properties), and reading the file back pins that Save created it.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json, Does.Not.Contain("forkPath"));
            Assert.That(json, Does.Not.Contain("skipHiddenDirectories"));
            Assert.That(json, Does.Not.Contain("includeTempDirectories"));
        }
    }

    [TestCase(2)]
    [TestCase(4)]
    public async Task Save_CreatesMissingDirectories(int depth)
    {
        var config = new GitWizardConfiguration();
        var segments = Enumerable.Range(1, depth).Select(level => $"level{level}").ToArray();
        var directory = Path.Combine([_tempRoot!, .. segments]);
        var jsonPath = Path.Combine(directory, "config.json");

        await config.SaveAsync(jsonPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(directory), Is.True);
            Assert.That(File.Exists(jsonPath), Is.True);
        }
    }

    [Test]
    public void GetConfigurationAtPath_ReturnsNull_ForNonExistentFile()
    {
        var nonexistentPath = Path.Combine(_tempRoot!, "nonexistent.json");
        var result = GitWizardConfiguration.GetConfigurationAtPath(nonexistentPath);
        Assert.That(result, Is.Null);
    }

    [Test]
    public void GetConfigurationAtPath_ReturnsNull_ForInvalidJson()
    {
        var invalidPath = Path.Combine(_tempRoot!, "invalid.json");
        File.WriteAllText(invalidPath, "not json {{{");

        var result = GitWizardConfiguration.GetConfigurationAtPath(invalidPath);
        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task GetConfigurationAtPathAsync_ReturnsNull_ForInvalidJson()
    {
        var invalidPath = Path.Combine(_tempRoot!, "invalid-async.json");
        await File.WriteAllTextAsync(invalidPath, "not json {{{");

        var result = await GitWizardConfiguration.GetConfigurationAtPathAsync(invalidPath);
        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task SaveAsync_CanWriteGlobalConfiguration()
    {
        var config = new GitWizardConfiguration
        {
            SearchPaths = { "/global/test" }
        };

        await config.SaveAsync(GitWizardConfiguration.GetGlobalConfigurationPath());

        var loaded = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        Assert.That(loaded.SearchPaths, Does.Contain("/global/test"));
    }

    [Test]
    public async Task FullWidthDismissalsRoundTripWithoutLowHalfCollisions()
    {
        const ulong first = 0x0000000100000001;
        const ulong second = 0x0000000200000001;
        var configuration = new GitWizardConfiguration { IgnoredJournalWarnings = [first, second] };
        var path = Path.Combine(_tempRoot!, "full-width-dismissals.json");

        await configuration.SaveAsync(path);
        var loaded = await GitWizardConfiguration.GetConfigurationAtPathAsync(path);

        Assert.That(loaded, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded!.IgnoredJournalWarnings, Is.EqualTo([first, second]));
            Assert.That(loaded.IgnoredJournalWarnings, Does.Not.Contain(1UL));
        }
    }

    [Test]
    public async Task LegacyV2DismissalsLoadAndSaveUnderCurrentKey()
    {
        const ulong serial = 0x0000000100000001;
        var legacyPath = Path.Combine(_tempRoot!, "legacy-v2-dismissals.json");
        await File.WriteAllTextAsync(legacyPath,
            $$"""
            {
              "forkPath": "/custom/fork",
              "ignoredJournalWarningsV2": [{{serial}}]
            }
            """);

        var loaded = await GitWizardConfiguration.GetConfigurationAtPathAsync(legacyPath);

        Assert.That(loaded, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loaded!.IgnoredJournalWarnings, Is.EqualTo([serial]));
            Assert.That(loaded.ForkPath, Is.EqualTo("/custom/fork"));
        }

        var savedPath = Path.Combine(_tempRoot!, "migrated-dismissals.json");
        await loaded.SaveAsync(savedPath);
        var savedJson = await File.ReadAllTextAsync(savedPath);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(savedJson, Does.Contain("\"ignoredJournalWarnings\""));
            Assert.That(savedJson, Does.Contain(serial.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            Assert.That(savedJson, Does.Not.Contain("ignoredJournalWarningsV2"));
        }
    }

    [Test]
    public void GetGlobalConfiguration_ReturnsSameInstance()
    {
        var first = GitWizardConfiguration.GetGlobalConfiguration();
        var second = GitWizardConfiguration.GetGlobalConfiguration();

        Assert.That(second, Is.SameAs(first));
    }

    [Test]
    public async Task GetGlobalConfigurationAsync_ReturnsSameInstance()
    {
        var first = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        var second = await GitWizardConfiguration.GetGlobalConfigurationAsync();

        Assert.That(second, Is.SameAs(first));
    }

    [Test]
    public async Task GetGlobalConfigurationAsync_CompletesSynchronously_WhenAlreadyLoaded()
    {
        var loadedConfiguration = await GitWizardConfiguration.GetGlobalConfigurationAsync();

        var task = GitWizardConfiguration.GetGlobalConfigurationAsync();

        Assert.That(task.IsCompletedSuccessfully, Is.True,
            "The cached configuration path should complete synchronously without I/O.");
        var result = await task;
        Assert.That(result, Is.SameAs(loadedConfiguration));
    }

    [Test]
    public async Task GetGlobalConfigurationAsync_WhenFirstReadCanceled_DoesNotCacheDefaults()
    {
        var savedSearchRoot = Path.Combine(_tempRoot!, "saved-search-root");
        var saved = new GitWizardConfiguration();
        saved.SearchPaths.Add(savedSearchRoot);
        await saved.SaveAsync(GitWizardConfiguration.GetGlobalConfigurationPath(), TestContext.CurrentContext.CancellationToken);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var cancellationToken = cts.Token;

        Assert.That(
            async () => await GitWizardConfiguration.GetGlobalConfigurationAsync(cancellationToken),
            Throws.InstanceOf<OperationCanceledException>());

        var loaded = await GitWizardConfiguration.GetGlobalConfigurationAsync(TestContext.CurrentContext.CancellationToken);
        Assert.That(loaded.SearchPaths, Is.EqualTo([savedSearchRoot]),
            "A canceled first read must not memoize default configuration in place of the saved file.");
    }

    [Test]
    public void GetGlobalConfigurationPath_ReturnsNonEmpty()
    {
        var path = GitWizardConfiguration.GetGlobalConfigurationPath();
        Assert.That(path, Is.Not.Null);
        Assert.That(path, Is.Not.Empty);
        Assert.That(path, Does.EndWith("config.json"));
    }

    [Test]
    public void AddIgnoredPath_KeepsSorted()
    {
        var config = new GitWizardConfiguration();
        config.IgnoredPaths.Add("/c/path");
        config.IgnoredPaths.Add("/a/path");
        config.IgnoredPaths.Add("/b/path");

        var paths = config.IgnoredPaths.ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(paths[0], Is.EqualTo("/a/path"));
            Assert.That(paths[1], Is.EqualTo("/b/path"));
            Assert.That(paths[2], Is.EqualTo("/c/path"));
        }
    }

    [Test]
    public void AddSearchPath_KeepsSorted()
    {
        var config = new GitWizardConfiguration();
        config.SearchPaths.Add("/c/search");
        config.SearchPaths.Add("/a/search");
        config.SearchPaths.Add("/b/search");

        var paths = config.SearchPaths.ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(paths[0], Is.EqualTo("/a/search"));
            Assert.That(paths[1], Is.EqualTo("/b/search"));
            Assert.That(paths[2], Is.EqualTo("/c/search"));
        }
    }

    [Test]
    public async Task GetConfigurationAtPath_ReturnsLoadedConfiguration()
    {
        TestUtilities.ResetStaticCaches();

        var configPath = Path.Combine(_tempRoot!, "load_test.json");
        var config = new GitWizardConfiguration { SearchPaths = { "/dup" } };
        await config.SaveAsync(configPath);

        var loaded = await GitWizardConfiguration.GetConfigurationAtPathAsync(configPath);
        Assert.That(loaded, Is.Not.Null);
        Assert.That(loaded!.SearchPaths, Does.Contain("/dup"));
    }
}


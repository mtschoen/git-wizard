using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

[NonParallelizable]
public class SearchPathsTests
{
    TempDirectory? _tempDirectory;
    string? _tempRoot;

    [SetUp]
    public void SetUp()
    {
        _tempDirectory = new TempDirectory("SearchPathsTests");
        _tempRoot = _tempDirectory.Path;
    }

    [TearDown]
    public void TearDown()
    {
        _tempDirectory?.Dispose();
    }

    [Test]
    public void PrettyPrintPath_ExpandsEnvironmentVariables()
    {
        var originalHome = Environment.GetEnvironmentVariable("HOME");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Environment.SetEnvironmentVariable("HOME", home);
        try
        {
            var result = SearchPaths.PrettyPrintPath("%HOME%");
            Assert.That(result, Is.EqualTo(home));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", originalHome);
        }
    }

    [TestCase("~/Documents")]
    [TestCase(@"~\Documents")]
    public void PrettyPrintPath_ExpandsTildePrefix(string input)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var result = SearchPaths.PrettyPrintPath(input);
        Assert.That(result, Is.EqualTo(Path.Combine(profile, "Documents")));
    }

    [TestCase("~/Documents", "Documents")]
    [TestCase("~/Library", "Library")]
    [TestCase("~/.Trash", ".Trash")]
    [TestCase("~", "")]
    public void ExpandIgnoredPath_ExpandsTheHomeDirectoryAlias(string input, string expectedSuffix)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var expected = SearchPaths.ResolveOnDiskPath(Path.Combine(profile, expectedSuffix));

        var result = SearchPaths.ExpandIgnoredPath(input);

        Assert.That(result, Is.EqualTo(expected));
    }

    [Test]
    public void PrettyPrintPath_ExpandsStandaloneTilde()
    {
        var result = SearchPaths.PrettyPrintPath("~");
        Assert.That(result, Is.EqualTo(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
    }

    [Test]
    public void PrettyPrintPath_TildeSlashBackslash_PreservesLiteralBackslashOnPosix()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var expected = OperatingSystem.IsWindows()
            ? Path.Join(profile, "repo")
            : Path.Join(profile, @"\repo");

        var result = SearchPaths.PrettyPrintPath(@"~/\repo");

        Assert.That(result, Is.EqualTo(expected));
    }

    [Test]
    public void PrettyPrintPath_PassesThroughPathWithoutEnvVars()
    {
        const string path = "/some/fixed/path";
        var result = SearchPaths.PrettyPrintPath(path);
        Assert.That(result, Is.EqualTo(path));
    }

    [Test]
    public void PrettyPrintPath_HandlesEmptyPath()
    {
        var result = SearchPaths.PrettyPrintPath("");
        Assert.That(result, Is.EqualTo(""));
    }

    [Test]
    public void PrettyPrintPath_ExpandsInMixedPath()
    {
        var originalHome = Environment.GetEnvironmentVariable("HOME");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Environment.SetEnvironmentVariable("HOME", home);
        try
        {
            var result = SearchPaths.PrettyPrintPath("%HOME%/some/subdir");
            Assert.That(result, Is.EqualTo(home + "/some/subdir"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", originalHome);
        }
    }

    [Test]
    public void PrettyPrintPath_DoesNotRequireDirectoryToExist()
    {
        var originalHome = Environment.GetEnvironmentVariable("HOME");
        var nonExistentHome = Path.Combine(_tempRoot!, "no-such-home");
        Environment.SetEnvironmentVariable("HOME", nonExistentHome);
        try
        {
            var result = SearchPaths.PrettyPrintPath("%HOME%");
            Assert.That(result, Is.EqualTo(nonExistentHome));
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", originalHome);
        }
    }

    [TestCase("/nonexistent/path/that/does/not/exist")]
    [TestCase("")]
    [TestCase("   ")]
    public void ExpandSearchPath_ReturnsNull_ForNonExistentDirectory(string input)
    {
        var result = SearchPaths.ExpandSearchPath(input);
        Assert.That(result, Is.Null);
    }

    [Test]
    public void ExpandSearchPath_ReturnsExpandedPath_ForExistingDirectory()
    {
        var testDir = Path.Combine(_tempRoot!, "testdir");
        Directory.CreateDirectory(testDir);

        var result = SearchPaths.ExpandSearchPath(testDir);
        Assert.That(result, Is.Not.Null);
        Assert.That(result, Is.EqualTo(testDir).IgnoreCase);
    }

    [Test]
    public void ExpandSearchPath_ExpandsEnvironmentVariables()
    {
        Environment.SetEnvironmentVariable("TEST_EXPAND_PATH", _tempRoot);
        try
        {
            var result = SearchPaths.ExpandSearchPath("%TEST_EXPAND_PATH%");
            Assert.That(result, Is.Not.Null);
            Assert.That(result, Is.EqualTo(_tempRoot).IgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEST_EXPAND_PATH", null);
        }
    }

    [Test]
    public void ExpandSearchPath_ReturnsUserProfile()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var result = SearchPaths.ExpandSearchPath(profile);
        Assert.That(result, Is.EqualTo(SearchPaths.ResolveOnDiskPath(profile)));
    }

    static readonly string[] BareAndNativeSeparatorTildeInputs = ["~", "~" + Path.DirectorySeparatorChar];

    [TestCaseSource(nameof(BareAndNativeSeparatorTildeInputs))]
    public void ExpandSearchPath_BareTilde_ExpandsToUserProfile(string input)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var result = SearchPaths.ExpandSearchPath(input);
        Assert.That(result, Is.EqualTo(SearchPaths.ResolveOnDiskPath(profile)));
    }

    [Test]
    public void ExpandSearchPath_TildeRelativeExistingDirectory_KeepsTheSuffix()
    {
        // The bare-tilde pins above cannot see the suffix: dropping the AsSpan(1) that appends
        // everything after "~" still maps "~" to the profile. This is the only pin that requires a
        // tilde-relative child to resolve below the profile, so it is the regression guard for that
        // collapse. The home directory is injected as a scratch directory this test owns, so the
        // real user profile is never written, whatever GITWIZARD_HOME says.
        using var home = new TempDirectory();
        var ownedLeaf = "gw-tilde-existing-" + Guid.NewGuid().ToString("N");
        var ownedDirectory = Path.Combine(home.Path, ownedLeaf);
        Directory.CreateDirectory(ownedDirectory);

        var result = SearchPaths.ExpandSearchPath(Path.Combine("~", ownedLeaf), home.Path);

        Assert.That(result, Is.EqualTo(SearchPaths.ResolveOnDiskPath(ownedDirectory)));
    }

    [Test]
    public void ExpandSearchPath_TildeRelativeMissingDirectory_ReturnsNull()
    {
        var result = SearchPaths.ExpandSearchPath(Path.Combine("~", "gw-tilde-missing-" + Guid.NewGuid().ToString("N")));
        Assert.That(result, Is.Null);
    }

    [Test]
    public void ExpandSearchPath_TildeUserName_IsNotTreatedAsHome()
    {
        var result = SearchPaths.ExpandSearchPath("~git-wizard-no-such-user");
        Assert.That(result, Is.Null);
    }

    [Test]
    public void ExpandSearchPath_TildeWithDriveQualifiedSuffix_DoesNotDiscardHome()
    {
        using var home = new TempDirectory();
        var outsideDir = Path.Combine(_tempRoot!, "outside-repo");
        Directory.CreateDirectory(outsideDir);

        var result = SearchPaths.ExpandSearchPath("~/" + outsideDir, home.Path);

        Assert.That(result, Is.Null);
    }

    [Test]
    public void ExpandIgnoredPath_ExpandsPath_WithoutRequiringDirectoryExistence()
    {
        var nonExistent = Path.Combine(_tempRoot!, "does-not-exist");
        var result = SearchPaths.ExpandIgnoredPath(nonExistent);
        Assert.That(result, Is.Not.Null);
        Assert.That(result, Is.EqualTo(nonExistent).IgnoreCase);
    }

    [TestCase("")]
    [TestCase("   ")]
    public void ExpandIgnoredPath_ReturnsNull_ForNullOrWhiteSpace(string input)
    {
        Assert.That(SearchPaths.ExpandIgnoredPath(input), Is.Null);
    }

    [Test]
    public void ExpandIgnoredPath_ExpandsEnvironmentVariables()
    {
        Environment.SetEnvironmentVariable("TEST_IGNORED_PATH", _tempRoot);
        try
        {
            var result = SearchPaths.ExpandIgnoredPath("%TEST_IGNORED_PATH%");
            Assert.That(result, Is.Not.Null);
            Assert.That(result, Is.EqualTo(_tempRoot).IgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TEST_IGNORED_PATH", null);
        }
    }

    [Test]
    public void ExpandIgnoredPaths_ExpandsCollectionAndFiltersNulls()
    {
        var nonExistentPath = Path.Combine(_tempRoot!, "another-non-existent-dir");
        var result = SearchPaths.ExpandIgnoredPaths([nonExistentPath, "", "   "]);

        Assert.That(result, Has.Count.EqualTo(1));
        Assert.That(result.Single(), Does.EndWith("another-non-existent-dir"));
    }
}

using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>
/// Windows matches paths case-insensitively, so the casing a path is typed with can differ from the casing the
/// directory is stored with. Published paths and root keys must carry the stored casing.
/// </summary>
[TestFixture]
[NonParallelizable]
public class OnDiskPathCasingTests
{
    TempDirectory _tempDirectory = null!;
    string _storedRoot = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDirectory = new TempDirectory("gw-casing-");
        var root = Path.Combine(_tempDirectory.Path, "MixedCaseRoot");
        Directory.CreateDirectory(root);
        _storedRoot = SearchPaths.ResolveOnDiskPath(root);
    }

    [TearDown]
    public void TearDown()
    {
        TempDirectories.IsTempPathOverride = null;
        _tempDirectory.Dispose();
    }

    static string Typed(string path) => path.ToUpperInvariant();

    bool IsCaseInsensitiveVolume() =>
        Directory.Exists(Path.Combine(Path.GetDirectoryName(_storedRoot)!, "MIXEDCASEROOT"));

    void RequireCaseInsensitiveFilesystem()
    {
        if (!IsCaseInsensitiveVolume())
        {
            Assert.Ignore("Typed casing only differs from stored casing on case-insensitive volumes.");
        }
    }

    void RequireCaseSensitiveFilesystem()
    {
        if (IsCaseInsensitiveVolume())
        {
            Assert.Ignore("Case-sensitive volume behavior requires a case-sensitive filesystem.");
        }
    }

    [Test]
    [Category("OsSpecific")]
    public void SearchRoot_PublishesStoredCasingOfATypedRoot()
    {
        RequireCaseInsensitiveFilesystem();

        var expanded = PathAdmission.Evaluate(Typed(_storedRoot) + Path.DirectorySeparatorChar, PathAdmissionContext.SearchRoot).AdmittedPath;

        Assert.That(expanded, Is.EqualTo(_storedRoot));
    }

    [Test]
    [Category("OsSpecific")]
    public void ExpandIgnoredPath_PublishesStoredCasingOfATypedRoot()
    {
        RequireCaseInsensitiveFilesystem();

        var expanded = SearchPaths.ExpandIgnoredPath(Typed(_storedRoot));

        Assert.That(expanded, Is.EqualTo(_storedRoot));
    }

    [Test]
    public void ExpandIgnoredPath_KeepsTypedCasingBelowTheFirstMissingSegment()
    {
        var typed = Path.Combine(_storedRoot, "Absent", "Child");

        var expanded = SearchPaths.ExpandIgnoredPath(typed);

        Assert.That(expanded, Is.EqualTo(typed));
    }

    [Test]
    public void WalkRoute_PublishesStoredCasingOfRepositories()
    {
        var repository = Path.Combine(_storedRoot, "MixedRepo");
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        TempDirectories.IsTempPathOverride = _ => false;
        var request = new DiscoveryRequest(
            new GitWizardConfiguration { IncludeTempDirectories = true }, DiscoveryPurpose.Ordinary, false, true, []);

        var result = EnumeratedDiscovery.Discover(request, _storedRoot);

        Assert.That(result.Paths, Is.EqualTo([repository]));
    }

    [Test]
    [Category("OsSpecific")]
    public void ExpandAllClonePaths_PublishesStoredCasingAndDedupsTypedCasings()
    {
        RequireCaseInsensitiveFilesystem();
        var repository = Path.Combine(_storedRoot, "MixedRepo");
        Repository.Init(repository);

        var expanded = RepositoryInventory.ExpandAllClonePaths([Typed(repository), repository + Path.DirectorySeparatorChar]);

        Assert.That(expanded, Is.EqualTo([repository]));
    }

    [Test]
    public void ResolveOnDiskPath_SegmentUnderAnUnlistableDirectory_KeepsTheTypedCasing()
    {
        var locked = Path.Combine(_storedRoot, "Locked");
        Directory.CreateDirectory(locked);
        using var restore = DeniedDirectory.Deny(locked);

        var resolved = SearchPaths.ResolveOnDiskPath(Path.Combine(locked, "ChIlD"));

        Assert.That(resolved, Is.EqualTo(Path.Combine(SearchPaths.ResolveOnDiskPath(locked), "ChIlD")));
    }

    [Test]
    public void ResolveOnDiskPath_StripsTrailingDirectorySeparators()
    {
        var repository = Path.Combine(_storedRoot, "MixedRepo");
        Directory.CreateDirectory(repository);

        var resolved = SearchPaths.ResolveOnDiskPath(repository + Path.DirectorySeparatorChar);

        Assert.That(resolved, Is.EqualTo(repository));
    }

    [Test]
    [Category("OsSpecific")]
    public void ResolveOnDiskPath_HiddenSegment_RestoresStoredCasing()
    {
        RequireCaseInsensitiveFilesystem();
        var hiddenParent = Path.Combine(_storedRoot, ".hidden");
        var repository = Path.Combine(hiddenParent, "MixedRepo");
        Directory.CreateDirectory(repository);
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(hiddenParent, File.GetAttributes(hiddenParent) | FileAttributes.Hidden);
        }

        var resolved = SearchPaths.ResolveOnDiskPath(Path.Combine(_storedRoot, ".HIDDEN", "mixedrepo"));

        Assert.That(resolved, Is.EqualTo(repository));
    }

    [Test]
    public void SelectStoredName_PrefersExactCaseOverCaseInsensitiveMatch()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SearchPaths.SelectStoredName(["repo", "Repo"], "Repo"), Is.EqualTo("Repo"));
            Assert.That(SearchPaths.SelectStoredName(["Repo", "repo"], "repo"), Is.EqualTo("repo"));
            Assert.That(SearchPaths.SelectStoredName(["Repo"], "repo"), Is.EqualTo("Repo"));
        }
    }

    [Test]
    [Category("OsSpecific")]
    public void ResolveOnDiskPath_CaseSensitiveVolume_PreservesBothExactSpellings()
    {
        RequireCaseSensitiveFilesystem();
        var upper = Path.Combine(_storedRoot, "Repo");
        var lower = Path.Combine(_storedRoot, "repo");
        Directory.CreateDirectory(upper);
        Directory.CreateDirectory(lower);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SearchPaths.ResolveOnDiskPath(upper), Is.EqualTo(upper));
            Assert.That(SearchPaths.ResolveOnDiskPath(lower), Is.EqualTo(lower));
        }
    }

    [Test]
    [Category("OsSpecific")]
    public void ResolveOnDiskPath_CaseSensitiveVolume_DoesNotRewriteMissingCasingToSibling()
    {
        RequireCaseSensitiveFilesystem();
        var existing = Path.Combine(_storedRoot, "Repo");
        var missing = Path.Combine(_storedRoot, "repo");
        Directory.CreateDirectory(existing);

        var resolved = SearchPaths.ResolveOnDiskPath(missing);

        Assert.That(resolved, Is.EqualTo(missing));
    }
}

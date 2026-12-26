using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

// Issue 634: Linux change events name the real directory, so configured roots that are symbolic link
// aliases must resolve to the real path before the change filter compares them lexically.
public class SymbolicLinkRootResolutionTests
{
    static readonly Dictionary<string, string> Links = new(StringComparer.Ordinal)
    {
        ["/srv/links/alias"] = "/data/real",
        ["/srv/links/relative"] = "../../data/real",
        ["/srv/links/chain"] = "/srv/links/alias",
        ["/srv/links/loop"] = "/srv/links/loop",
        ["/work/links/alias"] = "../data/child",
    };

    static string? ReadLink(string path) => Links.GetValueOrDefault(path);

    static VolumeChangeEntry Modified(string fullPath) => new(fullPath, VolumeEntryKind.Modified);

    [TestCase("/srv/links/alias", "/data/real")]
    [TestCase("/srv/links/alias/repo", "/data/real/repo")]
    [TestCase("/srv/links/relative/repo", "/data/real/repo")]
    [TestCase("/srv/links/chain/repo", "/data/real/repo")]
    [TestCase("/srv/links/plain/repo", "/srv/links/plain/repo")]
    [TestCase("/srv/links/alias/../other", "/data/other")]
    [TestCase("links/alias/../repo", "/work/data/repo")]
    public void ResolveSymbolicLinks_ResolvesLinksInAnyComponent(string path, string expected) =>
        Assert.That(SearchPaths.ResolveSymbolicLinks(path, ReadLink, "/work"), Is.EqualTo(expected));

    [Test]
    public void ResolveSymbolicLinks_LoopKeepsTheUnresolvedPath() =>
        Assert.That(SearchPaths.ResolveSymbolicLinks("/srv/links/loop/repo", ReadLink), Is.EqualTo("/srv/links/loop/repo"));

    [Test]
    public void Classify_EventAtTheResolvedTarget_IsMissedForAnAliasOnlyRoot()
    {
        var filter = new RepositoryChangeFilter(["/srv/links/alias/repo"]);

        var result = filter.Classify([Modified("/data/real/repo/file.txt")]);

        Assert.That(result.Changed, Is.Empty);
    }

    [Test]
    public void Classify_EventAtTheResolvedTarget_IsRecognizedWhenTheRootIsResolved()
    {
        var resolved = SearchPaths.ResolveSymbolicLinks("/srv/links/alias/repo", ReadLink);
        var filter = new RepositoryChangeFilter([resolved], ["/data/real"]);

        var result = filter.Classify([
            Modified("/data/real/repo/file.txt"),
            Modified("/data/other/repo/file.txt"),
            Modified("/srv/links/alias/repo/file.txt")]);

        Assert.That(result.Changed, Is.EqualTo(["/data/real/repo"]));
    }

    [Test]
    [Category("OsSpecific")]
    public void ExpandRootPaths_ResolvesRealSymbolicLinksBeforeParentTraversal_Issue634()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Symbolic link resolution applies to POSIX paths; Linux only (not run on Windows).");
        }

        using var temp = new TempDirectory("gw-symlink-");
        var dataDirectory = Directory.CreateDirectory(Path.Combine(temp.Path, "data")).FullName;
        Directory.CreateDirectory(Path.Combine(dataDirectory, "child", "child-repo"));
        Directory.CreateDirectory(Path.Combine(dataDirectory, "repo"));
        var linksDirectory = Directory.CreateDirectory(Path.Combine(temp.Path, "links")).FullName;
        Directory.CreateDirectory(Path.Combine(linksDirectory, "decoy"));
        var alias = Path.Combine(linksDirectory, "alias");
        Directory.CreateSymbolicLink(alias, "../data/child");
        var relativeAlias = Path.GetRelativePath(Directory.GetCurrentDirectory(), alias);
        var decoyPath = $"{alias}/../decoy";

        var scope = DiscoveryScope.Create(new DiscoveryRequest(
            new GitWizardConfiguration
            {
                SearchPaths = { $"{relativeAlias}/../repo", Path.Combine(alias, "child-repo"), decoyPath },
                IgnoredPaths = { $"{relativeAlias}/../ignored" },
            },
            DiscoveryPurpose.Watch,
            false,
            false,
            [$"{alias}/../retained"]));

        var resolvedData = SearchPaths.ResolveOnDiskPath(dataDirectory);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(scope.SearchRoots, Is.EqualTo([
                Path.Combine(resolvedData, "repo"),
                Path.Combine(resolvedData, "child", "child-repo"),
            ]));
            Assert.That(scope.ExpansionErrors.Keys, Is.EqualTo([decoyPath]));
            Assert.That(scope.IgnoredRoots, Is.EqualTo([Path.Combine(resolvedData, "ignored")]));
            Assert.That(scope.RetainedRoots, Is.EqualTo([Path.Combine(resolvedData, "retained")]));
        }
    }
}

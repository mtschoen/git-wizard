using GitWizard.Watch;
using GitWizard.Watch.Linux;

namespace GitWizardTests.Watch.Linux;

// Pure over the armed roots and their filesystem identity, so it runs on every platform.
[TestFixture]
public class MountRootTableCollapseTests
{
    static VolumeWatchStatus CaughtUp(string root) => VolumeWatchStatus.CaughtUp(root, VolumeBlockOrigin.Unknown);

    static string[] Collapse(IReadOnlyList<VolumeWatchStatus> statuses, Dictionary<string, long> filesystemByRoot) =>
        [.. MountRootTable.CollapseNestedRoots(statuses, filesystemByRoot).Select(status => status.Volume)];

    [Test]
    public void RetainedRootNestedUnderSearchRootOnOneFilesystem_ReportsOneLocation()
    {
        var statuses = new[] { CaughtUp("/data/root"), CaughtUp("/data/root/seed-repo") };
        var filesystems = new Dictionary<string, long> { ["/data/root"] = 7, ["/data/root/seed-repo"] = 7 };

        Assert.That(Collapse(statuses, filesystems), Is.EqualTo(["/data/root"]));
    }

    [Test]
    public void RetainedRootOnAnotherFilesystem_StaysListed()
    {
        var statuses = new[] { CaughtUp("/data/root"), CaughtUp("/data/root/mounted-repo") };
        var filesystems = new Dictionary<string, long> { ["/data/root"] = 7, ["/data/root/mounted-repo"] = 8 };

        Assert.That(Collapse(statuses, filesystems), Is.EqualTo(["/data/root", "/data/root/mounted-repo"]));
    }

    [Test]
    public void SiblingPathSharingOnlyAStringPrefix_StaysListed()
    {
        var statuses = new[] { CaughtUp("/data/root"), CaughtUp("/data/root2") };
        var filesystems = new Dictionary<string, long> { ["/data/root"] = 7, ["/data/root2"] = 7 };

        Assert.That(Collapse(statuses, filesystems), Is.EqualTo(["/data/root", "/data/root2"]));
    }

    [Test]
    public void CaseDistinctPosixPaths_AreNotNested()
    {
        var statuses = new[] { CaughtUp("/data/Root"), CaughtUp("/data/root/repo") };
        var filesystems = new Dictionary<string, long> { ["/data/Root"] = 7, ["/data/root/repo"] = 7 };

        Assert.That(Collapse(statuses, filesystems), Is.EqualTo(["/data/Root", "/data/root/repo"]));
    }

    [Test]
    public void RetainedRootOutsideEverySearchRoot_StaysListed()
    {
        var statuses = new[] { CaughtUp("/data/root"), CaughtUp("/srv/other-repo") };
        var filesystems = new Dictionary<string, long> { ["/data/root"] = 7, ["/srv/other-repo"] = 7 };

        Assert.That(Collapse(statuses, filesystems), Is.EqualTo(["/data/root", "/srv/other-repo"]));
    }

    [Test]
    public void SeveralHundredRetainedRootsUnderOneSearchRoot_ReportOneLocation()
    {
        var filesystems = new Dictionary<string, long> { ["/data/root"] = 7 };
        var statuses = new List<VolumeWatchStatus> { CaughtUp("/data/root") };
        for (var index = 0; index < 400; index++)
        {
            var repository = $"/data/root/group-{index % 10}/repo-{index}";
            filesystems[repository] = 7;
            statuses.Add(CaughtUp(repository));
        }

        Assert.That(Collapse(statuses, filesystems), Is.EqualTo(["/data/root"]));
    }

    [Test]
    public void NestedRootWhoseEnclosingRootFailedToMark_StaysListed()
    {
        var statuses = new[]
        {
            VolumeWatchStatus.Excluded("/data/root", VolumeBlockOrigin.Unknown, "fanotify_mark failed"),
            CaughtUp("/data/root/seed-repo")
        };
        var filesystems = new Dictionary<string, long> { ["/data/root/seed-repo"] = 7 };

        Assert.That(Collapse(statuses, filesystems), Is.EqualTo(["/data/root", "/data/root/seed-repo"]));
    }

    [Test]
    public void ExcludedNestedRoot_StaysListed()
    {
        var statuses = new[]
        {
            CaughtUp("/data/root"),
            VolumeWatchStatus.Excluded("/data/root/seed-repo", VolumeBlockOrigin.Unknown, "Directory does not exist")
        };
        var filesystems = new Dictionary<string, long> { ["/data/root"] = 7 };

        Assert.That(Collapse(statuses, filesystems), Is.EqualTo(["/data/root", "/data/root/seed-repo"]));
    }
}

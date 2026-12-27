using System.Text.Json;
using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

[NonParallelizable]
public class TempDirectoriesTests
{
    [Test]
    public void IsTempPath_UnderOtherProfilesWindowsTemp_IsTrue()
    {
        Assert.That(TempDirectories.IsTempPath(
            @"C:\Users\someone\AppData\Local\Temp\pytest-of-someone\pytest-12602\repo"), Is.True);
    }

    [Test]
    public void IsTempPath_ExactlyOtherProfilesWindowsTemp_IsTrue()
    {
        Assert.That(TempDirectories.IsTempPath(@"D:\Users\someone\AppData\Local\Temp"), Is.True);
    }

    [Test]
    public void IsTempPath_WindowsTempPatternIsCaseInsensitive()
    {
        Assert.That(TempDirectories.IsTempPath(@"c:\uSeRs\eXaMpLe\APPDATA\LOCAL\TEMP\repo"), Is.True);
    }

    [Test]
    public void IsTempPath_UserProfileOutsideTemp_IsFalse()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TempDirectories.IsTempPath(@"C:\Users\someone\AppData\Local\Programs\repo"), Is.False);
            Assert.That(TempDirectories.IsTempPath(@"C:\Users\someone\repos\repo"), Is.False);
        }
    }

    [Test]
    public void IsTempPath_OrdinaryWindowsPath_IsFalse()
    {
        Assert.That(TempDirectories.IsTempPath(@"C:\repos\repo-a"), Is.False);
    }

    [Test]
    public void IsTempPath_UncPathWithTempLikeSegments_IsFalse()
    {
        // The per-profile pattern is anchored to a drive letter, per the owner decision
        // (<drive>:\Users\<name>\AppData\Local\Temp).
        Assert.That(TempDirectories.IsTempPath(@"\\server\share\Users\someone\AppData\Local\Temp\repo"), Is.False);
    }

    [Test]
    public void IsTempPath_UnderPosixTmp_IsTrue()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TempDirectories.IsTempPath("/tmp/repo-a"), Is.True);
            Assert.That(TempDirectories.IsTempPath("/tmp"), Is.True);
        }
    }

    [Test]
    public void IsTempPath_PosixPathOutsideTmp_IsFalse()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TempDirectories.IsTempPath("/var/tmp/repo-a"), Is.False);
            Assert.That(TempDirectories.IsTempPath("/home/example/repos/repo-a"), Is.False);
        }
    }

    [Test, Platform("Win")]
    [Category("OsSpecific")]
    public void ExpandConcretePaths_UnreadableProfilesRoot_IgnoresItAndKeepsProcessTemp()
    {
        using var temp = new TempDirectory();
        Assert.That(TempDirectories.IsTempPath(temp.Path), Is.True);
        var missingDrive = Enumerable.Range('A', 26).Select(value => (char)value)
            .First(letter => DriveInfo.GetDrives().All(drive => drive.Name[0] != letter));
        string[] names = ["TEMP", "TMP", "TMPDIR"];
        var previous = names.Select(name => Environment.GetEnvironmentVariable(name)).ToArray();
        try
        {
            foreach (var name in names)
            {
                Environment.SetEnvironmentVariable(name, temp.Path);
            }

            var expanded = TempDirectories.ExpandConcretePaths($"{missingDrive}:\\");

            Assert.That(expanded, Is.EqualTo([temp.Path]));
        }
        finally
        {
            for (var index = 0; index < names.Length; index++)
            {
                Environment.SetEnvironmentVariable(names[index], previous[index]);
            }
        }
    }

    [Test]
    public void IsTempPath_UnderCurrentProcessTemp_IsTrue()
    {
        // TempDirectory.SystemTempPath resolves through TMP/TEMP on Windows and TMPDIR//tmp elsewhere,
        // the same roots the check captures.
        var underTemp = Path.Combine(TempDirectory.SystemTempPath, "gw-temp-check", "repo");
        Assert.That(TempDirectories.IsTempPath(underTemp), Is.True);
    }

    [Test]
    public void BuildTempRoots_ResolvesLinkedPosixTempRootsAndMatchesResolvedCandidates()
    {
        var links = new Dictionary<string, string>(StringComparer.Ordinal) { ["/var"] = "private/var", ["/tmp"] = "private/tmp" };
        var roots = TempDirectories.BuildTempRoots(["/var/folders/x/T/"], path => links.GetValueOrDefault(path));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TempDirectories.IsTempPath("/private/var/folders/x/T/repo", roots), Is.True);
            Assert.That(TempDirectories.IsTempPath("/var/folders/x/T/repo", roots), Is.True);
            Assert.That(TempDirectories.IsTempPath("/private/tmp/repo", roots), Is.True);
            Assert.That(TempDirectories.IsTempPath("/tmp/repo", roots), Is.True);
            Assert.That(TempDirectories.IsTempPath("/private/var/other/repo", roots), Is.False);
        }
    }

    [Test]
    public void BuildTempRoots_SkipsNonFullyQualifiedValuesBeforeResolvingLinks()
    {
        var queriedPaths = new List<string>();
        var roots = TempDirectories.BuildTempRoots(["var/folders/x/T/", "./tmp", "   ", @"C:\Temp"], path => { queriedPaths.Add(path); return null; });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(queriedPaths, Is.EqualTo(["/tmp"]));
            Assert.That(TempDirectories.IsTempPath("/var/folders/x/T/repo", roots), Is.False);
            Assert.That(TempDirectories.IsTempPath("/tmp/repo", roots), Is.True);
        }
    }

    [Test]
    public void ExpandTempRootPaths_NullResolverYieldsRawOnlyAndResolverYieldsRawAndResolved()
    {
        var rawOnly = TempDirectories.ExpandTempRootPaths(["/var/folders/x/T/", @"C:\Temp"], null).ToArray();
        var resolved = TempDirectories.ExpandTempRootPaths(["/var/folders/x/T/", "relative/tmp", @"C:\Temp"], path => $"/private{path.TrimEnd('/')}").ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rawOnly, Is.EqualTo(["/var/folders/x/T/", @"C:\Temp", "/tmp"]));
            Assert.That(resolved, Is.EqualTo(["/var/folders/x/T/", "/private/var/folders/x/T", "relative/tmp", @"C:\Temp", "/tmp", "/private/tmp"]));
        }
    }

    [Test, Category("OsSpecific")]
    public void ExpandConcretePaths_ResolvesLinkedTempDirectoryOutsideWindows()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Symbolic link resolution applies to POSIX paths.");
        }

        using var temp = new TempDirectory("gw-temp-link-");
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "root")).FullName;
        var tmpdir = Directory.CreateDirectory(Path.Combine(root, "tmpdir")).FullName;
        var link = Path.Combine(temp.Path, "link");
        Directory.CreateSymbolicLink(link, root);
        var previousTmpDir = Environment.GetEnvironmentVariable("TMPDIR");
        var previousOverride = TempDirectories.IsTempPathOverride;
        try
        {
            Environment.SetEnvironmentVariable("TMPDIR", Path.Combine(link, "tmpdir") + "/");
            TempDirectories.IsTempPathOverride = _ => true;
            Assert.That(TempDirectories.ExpandConcretePaths(root), Does.Contain(SearchPaths.ResolveOnDiskPath(tmpdir)));
        }
        finally
        {
            TempDirectories.IsTempPathOverride = previousOverride;
            Environment.SetEnvironmentVariable("TMPDIR", previousTmpDir);
        }
    }

    [Test, Category("OsSpecific")]
    public async Task CliScanOnly_ExcludesRepositoryUnderLinkedTmpDirOutsideWindows()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Symbolic link resolution applies to POSIX paths.");
        }

        var baseDirectory = TestUtilities.DefaultHome;
        Assume.That(baseDirectory, Is.Not.Null.And.Not.Empty);
        var scratch = Path.Combine(baseDirectory!, $"gw-linked-tmp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratch);
        try
        {
            var resolvedScratch = WatchPath.Parse(SearchPaths.ResolveOnDiskPath(scratch));
            var resolvedTmp = WatchPath.Parse(SearchPaths.ResolveOnDiskPath("/tmp"));
            Assume.That(
                resolvedScratch.IsUnderOrEqual(WatchPath.Parse("/tmp")) || resolvedScratch.IsUnderOrEqual(resolvedTmp),
                Is.False,
                "Scratch root must live outside /tmp so /tmp does not opt the entire search root in.");

            var root = Directory.CreateDirectory(Path.Combine(scratch, "root")).FullName;
            Directory.CreateDirectory(Path.Combine(root, "tmpdir", "repo", ".git"));
            var controlRepo = Directory.CreateDirectory(Path.Combine(root, "control", "repo")).FullName;
            Directory.CreateDirectory(Path.Combine(controlRepo, ".git"));
            var link = Path.Combine(scratch, "link");
            Directory.CreateSymbolicLink(link, root);
            var configPath = Path.Combine(scratch, "config.json");
            var resolvedRoot = SearchPaths.ResolveOnDiskPath(root);
            await File.WriteAllTextAsync(
                configPath,
                JsonSerializer.Serialize(new Dictionary<string, string[]> { ["SearchPaths"] = [resolvedRoot] }),
                TestContext.CurrentContext.CancellationToken).ConfigureAwait(false);
            var home = Directory.CreateDirectory(Path.Combine(scratch, "home")).FullName;

            var (exitCode, standardOutput, standardError) = await CliProcess.RunCliWithEnvironmentAsync(
                new Dictionary<string, string?> { ["GITWIZARD_HOME"] = home, ["TMPDIR"] = Path.Combine(link, "tmpdir") + "/", ["TEMP"] = null, ["TMP"] = null },
                "--scan-only", "--no-mft", "--config-path", configPath).ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(exitCode, Is.EqualTo(0), standardError);
                Assert.That(standardOutput, Does.Contain(SearchPaths.ResolveOnDiskPath(controlRepo)));
                Assert.That(standardOutput, Does.Not.Contain("tmpdir/repo"));
            }
        }
        finally
        {
            TempDirectory.DeleteTree(scratch);
        }
    }
}

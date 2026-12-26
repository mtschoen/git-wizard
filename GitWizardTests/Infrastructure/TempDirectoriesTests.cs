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
}

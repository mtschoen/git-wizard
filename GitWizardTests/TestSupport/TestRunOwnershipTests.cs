namespace GitWizardTests.TestSupport;

[TestFixture]
sealed class TestRunOwnershipTests
{
    static string CreateRunDirectory(TempDirectory parent, string name)
    {
        var directory = Path.Combine(parent.Path, name);
        Directory.CreateDirectory(Path.Combine(directory, "GitWizardHome-left"));
        return directory;
    }

    [Category("Slow")]
    [Test]
    public void SweepAbandoned_RemovesTheDirectoryOfAnExitedOwnerOnly()
    {
        using var parent = new TempDirectory("gw-sweep-");
        var abandoned = CreateRunDirectory(parent, "gw-run-abandoned");
        var running = CreateRunDirectory(parent, "gw-run-running");
        var token = TestContext.CurrentContext.CancellationToken;
        using var child = IdleChildProcess.Start(token);
        TestRunOwnership.Claim(abandoned, child.Id);
        TestRunOwnership.Claim(running);

        TestRunOwnership.SweepAbandoned(parent.Path, "gw-run-*");
        Assert.That(Directory.Exists(abandoned), Is.True, "the owner was still running");

        child.StandardInput.Close();
        ChildProcessWaits.WaitForExit(child, token);
        TestRunOwnership.SweepAbandoned(parent.Path, "gw-run-*");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(abandoned), Is.False);
            Assert.That(File.Exists(TestRunOwnership.MarkerPath(abandoned)), Is.False);
            Assert.That(Directory.Exists(running), Is.True);
            Assert.That(File.Exists(TestRunOwnership.MarkerPath(running)), Is.True);
        }
    }

    [Test]
    public void SweepAbandoned_RemovesADirectoryWhoseProcessIdWasReused()
    {
        using var parent = new TempDirectory("gw-sweep-");
        var directory = CreateRunDirectory(parent, "gw-run-reused");
        TestRunOwnership.Claim(directory);
        RewriteRecordLine(directory, 3, "an earlier start");

        TestRunOwnership.SweepAbandoned(parent.Path, "gw-run-*");

        Assert.That(Directory.Exists(directory), Is.False);
    }

    [TestCase(0, "another-machine")]
    [TestCase(1, "another-namespace")]
    [TestCase(2, "not a process id")]
    public void SweepAbandoned_KeepsADirectoryItCannotJudge(int line, string value)
    {
        using var parent = new TempDirectory("gw-sweep-");
        var directory = CreateRunDirectory(parent, "gw-run-unknown");
        var unrecorded = CreateRunDirectory(parent, "gw-run-unrecorded");
        TestRunOwnership.Claim(directory);
        RewriteRecordLine(directory, 3, "an earlier start");
        RewriteRecordLine(directory, line, value);

        TestRunOwnership.SweepAbandoned(parent.Path, "gw-run-*");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(directory), Is.True);
            Assert.That(Directory.Exists(unrecorded), Is.True);
        }
    }

    [Test]
    public void Release_KeepsTheRecordWhileTheDirectoryRemains()
    {
        using var parent = new TempDirectory("gw-sweep-");
        var directory = CreateRunDirectory(parent, "gw-run-held");
        TestRunOwnership.Claim(directory);

        TestRunOwnership.Release(directory);
        Assert.That(File.Exists(TestRunOwnership.MarkerPath(directory)), Is.True);

        Directory.Delete(directory, recursive: true);
        TestRunOwnership.Release(directory);
        Assert.That(File.Exists(TestRunOwnership.MarkerPath(directory)), Is.False);
    }

    [Test]
    public void RunRoot_IsClaimedByThisProcess() =>
        Assert.That(File.Exists(TestRunOwnership.MarkerPath(TempDirectory.RunRoot)), Is.True);

    static void RewriteRecordLine(string directory, int line, string value)
    {
        var record = File.ReadAllLines(TestRunOwnership.MarkerPath(directory));
        record[line] = value;
        File.WriteAllLines(TestRunOwnership.MarkerPath(directory), record);
    }
}

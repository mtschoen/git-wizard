namespace GitWizardTests.TestSupport;

[TestFixture]
sealed class TempDirectoryTests
{
    [Test]
    public void DisposeRemovesOwnedTreeContainingReadOnlyFiles()
    {
        var owned = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(owned.Path, "child"));
        var file = Path.Combine(owned.Path, "child", "read-only.txt");
        File.WriteAllText(file, "owned");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        owned.Dispose();

        // A cleanup that leaves a read-only tree behind must not be hidden by its diagnostic.
        Assert.That(Directory.Exists(owned.Path), Is.False);
    }

    [Test]
    public void FixtureNamesLeaveRoomForLinkedWorktreeMetadata()
    {
        using var owned = new TempDirectory("gw-scenario-wt-");
        using var reserved = new TempDirectory("gw-scenario-wt-", create: false);
        var rootName = Path.GetFileName(TempDirectory.RunRoot);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Path.GetDirectoryName(owned.Path), Is.EqualTo(TempDirectory.RunRoot));
            Assert.That(Path.GetDirectoryName(TempDirectory.RunRoot), Is.EqualTo(Path.TrimEndingDirectorySeparator(TempDirectory.SystemTempPath)));
            Assert.That(rootName, Does.StartWith(TempDirectory.RunRootPrefix));
            // A linked worktree uses fixture names twice, in <repo>/.git/worktrees/<checkout>.
            Assert.That(Path.GetFileName(owned.Path), Has.Length.LessThanOrEqualTo(24));
            Assert.That(reserved.Path, Is.Not.EqualTo(owned.Path));
            Assert.That(Directory.Exists(reserved.Path), Is.False);
        }
    }

    [Test]
    [Platform(Exclude = "Win")]
    [Category("OsSpecific")]
    public void RunRoot_HasNoSymbolicLinkInAnyComponent()
    {
        var linkedComponents = new List<string>();
        for (var directory = new DirectoryInfo(TempDirectory.RunRoot); directory is not null; directory = directory.Parent)
        {
            if (directory.LinkTarget is not null)
            {
                linkedComponents.Add(directory.FullName);
            }
        }

        Assert.That(linkedComponents, Is.Empty);
    }

    [Test]
    [Platform(Exclude = "Win")]
    [Category("OsSpecific")]
    public void ResolvePhysicalPath_ResolvesALinkedAncestor()
    {
        using var temporary = new TempDirectory();
        var physical = Directory.CreateDirectory(Path.Combine(temporary.Path, "physical", "child")).FullName;
        var alias = Path.Combine(temporary.Path, "alias");
        Directory.CreateSymbolicLink(alias, Path.Combine(temporary.Path, "physical"));

        Assert.That(TempDirectory.ResolvePhysicalPath(Path.Combine(alias, "child")), Is.EqualTo(physical));
    }

    [Test]
    public void EnsureWindowsTempPathBudget_RejectsOverBudgetWindowsRootOnly()
    {
        var atLimit = @"C:\" + new string('a', TempDirectory.WindowsMaxTempRootLength - 3);
        var overLimit = @"C:\" + new string('a', TempDirectory.WindowsMaxTempRootLength + 12);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => TempDirectory.EnsureWindowsTempPathBudget(atLimit, isWindows: true), Throws.Nothing);
            Assert.That(() => TempDirectory.EnsureWindowsTempPathBudget(overLimit, isWindows: false), Throws.Nothing);
            Assert.That(
                () => TempDirectory.EnsureWindowsTempPathBudget(overLimit, isWindows: true),
                Throws.InvalidOperationException.With.Message.Contains("shorter TEMP/TMP root"));
        }
    }

    [Test]
    [Platform("Win")]
    [Category("OsSpecific")]
    public void TryDelete_RetriesUntilTheHandleIsReleased()
    {
        using var scratch = new TempDirectory();
        var held = Path.Combine(scratch.Path, "held.txt");
        var handle = new FileStream(held, FileMode.Create, FileAccess.Write, FileShare.Read);
        var pauses = 0;

        var failure = TempDirectoryCleanup.TryDelete(scratch.Path, 3, () =>
        {
            pauses++;
            handle.Dispose();
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure, Is.Null);
            Assert.That(pauses, Is.EqualTo(1));
            Assert.That(Directory.Exists(scratch.Path), Is.False);
        }
    }

    [Category("Slow")]
    [Test]
    [Platform("Win")]
    [Category("OsSpecific")]
    public void Dispose_ReportsPathAndExceptionWhenHandleStaysOpen()
    {
        using var output = new StringWriter();
        var scratch = new TempDirectory(cleanupOutput: output);
        var scratchPath = scratch.Path;
        using var handle = new FileStream(Path.Combine(scratchPath, "held.txt"), FileMode.Create, FileAccess.Write, FileShare.Read);

        scratch.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(scratchPath), Is.True);
            Assert.That(output.ToString(), Does.StartWith($"TempDirectory could not delete {scratchPath}: {nameof(IOException)}: "));
        }
    }

    [Test]
    public void Dispose_PreservesReadOnlyTargetBeyondDirectoryLink()
    {
        using var external = new TempDirectory();
        var owned = new TempDirectory();
        var ownedPath = owned.Path;
        var sentinel = Path.Combine(external.Path, "sentinel.txt");
        File.WriteAllText(sentinel, "keep");
        File.SetAttributes(sentinel, FileAttributes.ReadOnly);
        Directory.CreateSymbolicLink(Path.Combine(ownedPath, "link-out"), external.Path);

        owned.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(ownedPath), Is.False);
            Assert.That(File.Exists(sentinel), Is.True);
            Assert.That(File.GetAttributes(sentinel).HasFlag(FileAttributes.ReadOnly), Is.True);
        }
    }

    [Category("Slow")]
    [Test]
    public void GitFixtures_LeaveNothingBehindAfterDispose()
    {
        var scenario = GitScenarioRepo.Create();
        var origin = scenario.AddOrigin();
        scenario.NewBranch("feature");
        scenario.Checkout("main");
        var worktree = scenario.AddWorktree("feature");
        var repository = TempRepoFixture.CreateWithInitialCommit();
        var paths = new[] { scenario.Path, origin, worktree, repository.Path };
        Assert.That(paths, Has.All.Matches<string>(Directory.Exists));

        scenario.Dispose();
        repository.Dispose();

        Assert.That(paths.Where(Directory.Exists), Is.Empty);
    }
}

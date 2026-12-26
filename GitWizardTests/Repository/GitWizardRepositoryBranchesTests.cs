using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>
/// Covers the branch inventory and checkout paths in
/// <see cref="GitWizardRepository"/> (the BranchesAndWorktrees partial): the full-inventory branch view, the actionable view,
/// upstream tracking, default-branch resolution, the deep-refresh index pass, and
/// <see cref="GitWizardRepository.CheckoutBranch"/>. Detached HEAD, divergence counts and worktrees have their own fixtures.
/// </summary>
public class GitWizardRepositoryBranchesTests
{
    [Test]
    public void CheckoutBranch_MovesWorkingTreeToBranchTip()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("feature", "feature.txt");
        var repo = new GitWizardRepository(fixture.Path);

        repo.CheckoutBranch("feature");

        using var library = new Repository(fixture.Path);
        var featureTip = library.Branches["feature"].Tip!.Sha;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(library.Head.Tip!.Sha, Is.EqualTo(featureTip),
                "Checkout must move HEAD to the named branch's tip commit.");
            Assert.That(library.Info.IsHeadDetached, Is.False,
                "Checkout must attach HEAD, or the next commit lands on no branch.");
            Assert.That(library.Head.FriendlyName, Is.EqualTo("feature"),
                "HEAD must name the branch that was checked out.");
            Assert.That(File.Exists(Path.Combine(fixture.Path, "feature.txt")), Is.True,
                "The branch's file must be present in the working tree after checkout.");
        }
    }

    [Test]
    public void CheckoutBranch_ThrowsWhenWorkingDirectoryEmpty()
    {
        var repo = new GitWizardRepository(string.Empty);

        Assert.Throws<InvalidOperationException>(() => repo.CheckoutBranch("main"));
    }

    [Test]
    public void CheckoutBranch_ThrowsForNonExistentWorkingDirectory()
    {
        var repo = new GitWizardRepository("/nonexistent");
        Assert.Throws<RepositoryNotFoundException>(() => repo.CheckoutBranch("main"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Refresh_DeepRefresh_RefreshesIndexWithoutError(bool modifyFile)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        if (modifyFile)
        {
            File.WriteAllText(Path.Combine(fixture.Path, "README.md"), "modified");
        }

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh(deepRefresh: true);

        Assert.That(repo.RefreshError, Is.Null);
        if (modifyFile)
        {
            Assert.That(repo.HasPendingChanges, Is.True);
        }
    }

    [Test]
    [Category("Slow")]
    public void Refresh_DeepRefreshUpdatesIndexWithManyModifiedFiles_Issue1116()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        // Long names make git's "needs update" output exceed a typical 64 KiB pipe.
        var fileNames = Enumerable.Range(0, 1_000)
            .Select(number => $"tracked-file-with-a-long-name-for-the-index-refresh-output-{number:D4}.txt")
            .ToArray();
        foreach (var fileName in fileNames)
        {
            File.WriteAllText(Path.Combine(fixture.Path, fileName), "initial");
        }

        TempRepoFixture.RunGit(fixture.Path, "add", "--all");
        string indexPath;
        using (var library = new Repository(fixture.Path))
        {
            var signature = new Signature("Test", "test@example.com", FixedTime.Offset);
            library.Commit("Add tracked files", signature, signature);
            indexPath = Path.Combine(library.Info.Path, "index");
        }

        foreach (var fileName in fileNames)
        {
            File.WriteAllText(Path.Combine(fixture.Path, fileName), "modified content");
        }

        var staleTime = FixedTime.Utc.AddDays(-1);
        File.SetLastWriteTimeUtc(indexPath, staleTime);
        File.SetLastWriteTimeUtc(Path.Combine(fixture.Path, "README.md"), staleTime);
        var staleIndexTimestamp = File.GetLastWriteTimeUtc(indexPath);
        var repo = new GitWizardRepository(fixture.Path);

        repo.Refresh(deepRefresh: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.GetLastWriteTimeUtc(indexPath), Is.Not.EqualTo(staleIndexTimestamp),
                "Deep refresh must persist the refreshed index even when many paths need updating.");
            Assert.That(repo.NumberOfPendingChanges, Is.EqualTo(fileNames.Length));
            Assert.That(repo.RefreshError, Is.Null);
        }
    }

    [Test]
    public void Refresh_ExcludesDefaultBranchAndBranchesAtDefaultTip()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();

        using (var repo = new Repository(fixture.Path))
        {
            repo.Branches.Add("samepoint", repo.Head.Tip);
        }

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.Branches, Is.Null);
            Assert.That(repository.DefaultBranch, Is.AnyOf("main", "master"));
        }
    }

    [Test]
    public void Refresh_ClearsBranchesWhenNoneRemainActionable()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("feature/ahead", "ahead.txt");

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();
        Assert.That(repository.Branches, Is.Not.Null, "precondition: unmerged branch detected");

        using (var repo = new Repository(fixture.Path))
        {
            repo.Branches.Remove("feature/ahead");
        }

        repository.Refresh();

        Assert.That(repository.Branches, Is.Null);
    }

    [Test]
    public void Refresh_AllBranchesIncludesDefaultAndBoringBranches()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using (var repo = new Repository(fixture.Path))
        {
            repo.Branches.Add("samepoint", repo.Head.Tip);
        }

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh(allBranches: true);

        Assert.That(repository.Branches, Is.Not.Null);
        var names = repository.Branches!.ConvertAll(b => b.Name);
        Assert.That(names, Does.Contain("samepoint"));
        var def = repository.Branches!.SingleOrDefault(b => b.Name == repository.DefaultBranch);
        Assert.That(def, Is.Not.Null);
        Assert.That(def!.MergedInto, Is.Null);
    }

    [Test]
    public void Refresh_BranchWithUpstream_HasUpstreamTrue()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();
        fixture.CommitOnNewBranch("tracked", "tracked.txt");

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh(allBranches: true);

        Assert.That(repo.Branches, Is.Not.Null);
        var defaultBranch = repo.Branches!.FirstOrDefault(b => b.Name == repo.DefaultBranch);
        Assert.That(defaultBranch, Is.Not.Null);
        Assert.That(defaultBranch!.HasUpstream, Is.True);
    }

    [Test]
    public void Refresh_BranchWithNoUpstream_HasUpstreamFalse()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("no-upstream", "no-upstream.txt");

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh(allBranches: true);

        Assert.That(repo.Branches, Is.Not.Null);
        var branch = repo.Branches!.FirstOrDefault(b => b.Name == "no-upstream");
        Assert.That(branch, Is.Not.Null);
        Assert.That(branch!.HasUpstream, Is.False);
    }

    [Test]
    public void Refresh_WithDevelopBranch_FallsBackToDevelop()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using (var libRepo = new Repository(fixture.Path))
        {
            var defaultName = libRepo.Head.FriendlyName;
            libRepo.Branches.Add("develop", libRepo.Head.Tip);
            libRepo.Branches.Add("other", libRepo.Head.Tip);
            Commands.Checkout(libRepo, libRepo.Branches["develop"]);
            libRepo.Branches.Remove(defaultName);
        }

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        Assert.That(repo.DefaultBranch, Is.EqualTo("develop"));
    }

    [Test]
    public void Refresh_DefaultBranch_ResolvesToMainOrMaster()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var repo = new GitWizardRepository(fixture.Path);

        repo.Refresh();

        Assert.That(repo.DefaultBranch, Is.AnyOf("main", "master"));
    }

    [Test]
    public void Refresh_BranchHasLastCommitDate()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.CommitOnNewBranch("dated", "dated.txt");

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh(allBranches: true);

        Assert.That(repo.Branches, Is.Not.Null);
        var dated = repo.Branches!.FirstOrDefault(b => b.Name == "dated");
        Assert.That(dated, Is.Not.Null);
        Assert.That(dated!.LastCommitDate, Is.Not.Null);
    }
}

using GitWizard;
using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>
/// A check that fails or cannot run is not a clean result: it is carried on the report as a
/// <see cref="GitWizardRepository.RefreshError"/> or an unknown submodule status, and the
/// checkout is not publish-ready (git-wizard#1231).
/// </summary>
[Category("Slow")]
public class GitWizardRepositoryFailedCheckTests
{
    const string SubmodulePath = "external/lib";

    static void CorruptLooseObject(string repositoryPath, string sha)
    {
        using var repository = new Repository(repositoryPath);
        var path = Path.Combine(repository.Info.Path, "objects", sha[..2], sha[2..]);
        Assert.That(path, Does.Exist, "the scenario needs a loose object to damage");
        File.SetAttributes(path, FileAttributes.Normal);
        File.WriteAllText(path, "damaged");
    }

    static GitWizardRepository Refresh(TempRepoFixture fixture)
    {
        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();
        return repository;
    }

    static void AssertFailedCheck(GitWizardRepository repository)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.RefreshError, Is.Not.Null.And.Not.Empty);
            Assert.That(repository.IsPublishReady, Is.False);
        }
    }

    static SubmoduleHealthInfo CheckPointer(TempRepoFixture fixture, ObjectId pointer)
    {
        var info = new SubmoduleHealthInfo { Path = SubmodulePath };
        using var repository = new Repository(fixture.Path);
        GitWizardRepository.CheckStaleUpstream(repository, SubmodulePath, pointer, info);
        return info;
    }

    static void AssertPointerUnknown(SubmoduleHealthInfo info)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(info.Status, Is.EqualTo(SubmoduleHealthStatus.UpstreamUnknown));
            Assert.That(info.Issues, Has.One.Contains(SubmodulePath));
        }
    }

    [Test]
    public void CheckStaleUpstream_PointerCommitMissingFromSubmodule_IsUnknown()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddSubmoduleBehindUpstream(SubmodulePath, commitsBehind: 0);

        AssertPointerUnknown(CheckPointer(fixture, new ObjectId(new string('d', 40))));
    }

    [Test]
    public void CheckStaleUpstream_SubmoduleIsNotARepository_IsUnknown()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        Directory.CreateDirectory(Path.Combine(fixture.Path, SubmodulePath));

        AssertPointerUnknown(CheckPointer(fixture, new ObjectId(new string('d', 40))));
    }

    [Test]
    public void Refresh_SubmoduleRemoteTipUnreadable_IsUnknownAndNotPublishReady()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var submoduleDirectory = fixture.AddSubmoduleBehindUpstream(SubmodulePath, commitsBehind: 1);
        string tip;
        using (var submodule = new Repository(submoduleDirectory))
        {
            tip = BaseBranchResolver.ResolveRemoteDefault(submodule, "origin")!.Tip.Sha;
        }

        CorruptLooseObject(submoduleDirectory, tip);

        var repository = Refresh(fixture);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.SubmoduleHealth, Does.ContainKey(SubmodulePath));
            Assert.That(repository.SubmoduleHealth.GetValueOrDefault(SubmodulePath)?.Status,
                Is.EqualTo(SubmoduleHealthStatus.UpstreamUnknown));
            Assert.That(repository.IsPublishReady, Is.False);
        }
    }

    [Test]
    public void Refresh_UpstreamHistoryUnreadable_IsNotPublishReady()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();
        fixture.AdvanceOriginIndependently("first.txt");
        fixture.AdvanceOriginIndependently("second.txt");
        TempRepoFixture.RunGit(fixture.Path, "fetch", "-q", "origin");
        string middle;
        using (var git = new Repository(fixture.Path))
        {
            middle = git.Head.TrackedBranch.Tip.Parents.Single().Sha;
        }

        CorruptLooseObject(fixture.Path, middle);

        AssertFailedCheck(Refresh(fixture));
    }

    // A null handle makes each check fail at its first use of the repository.
    [Test]
    public void RefreshRemoteDivergence_Failing_RecordsRefreshError()
    {
        var repository = new GitWizardRepository("/unused");

        repository.RefreshRemoteDivergence(null!);

        AssertFailedCheck(repository);
    }

    [Test]
    public void RefreshLocalOnlyCommits_Failing_RecordsRefreshError()
    {
        var repository = new GitWizardRepository("/unused");

        repository.RefreshLocalOnlyCommits(null!);

        AssertFailedCheck(repository);
    }

    [Test]
    public void RefreshBranchDivergence_Failing_RecordsRefreshError()
    {
        var repository = new GitWizardRepository("/unused");

        repository.RefreshBranchDivergence(null!, allBranches: false);

        AssertFailedCheck(repository);
    }

    [Test]
    public void RefreshPublishReadiness_Failing_RecordsRefreshError()
    {
        var repository = new GitWizardRepository("/unused");

        repository.RefreshPublishReadiness(null!);

        AssertFailedCheck(repository);
    }

    [Test]
    public void RefreshStashes_Failing_RecordsRefreshError()
    {
        var repository = new GitWizardRepository("/unused");

        repository.RefreshStashes(null!, baseTip: null);

        AssertFailedCheck(repository);
    }

    // The submodule's own status succeeded, so its changes are known even though a later check failed.
    [Test]
    public void Refresh_DirtySubmoduleWithAFailedHistoryCheck_StillDirtiesTheParent()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var submoduleDirectory = fixture.AddInitializedSubmodule(SubmodulePath);
        string middle;
        using (var submodule = new Repository(submoduleDirectory))
        {
            var original = submodule.Head.Tip;
            var first = submodule.ObjectDatabase.CreateCommit(original.Author, original.Committer, "first",
                original.Tree, [original], prettifyMessage: false);
            var second = submodule.ObjectDatabase.CreateCommit(original.Author, original.Committer, "second",
                original.Tree, [first], prettifyMessage: false);
            submodule.Branches.Add("side", second);
            middle = first.Sha;
            CorruptLooseObject(submoduleDirectory, middle);
        }

        File.WriteAllText(Path.Combine(submoduleDirectory, "untracked.txt"), "work");

        var repository = Refresh(fixture);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.Submodules!.Values.Single()!.RefreshError, Is.Not.Null,
                "precondition: the submodule's history check failed");
            Assert.That(repository.HasPendingChanges, Is.True);
        }
    }

    [Test]
    public void IsPublishReady_RefreshErrorOnTheCheckoutOrASubmodule_IsFalse()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddInitializedSubmodule(SubmodulePath);
        fixture.AddOriginRemoteAndPush();
        var repository = Refresh(fixture);
        var submodule = repository.Submodules!.Values.Single()!;
        Assert.That(repository.IsPublishReady, Is.True, "precondition: nothing wrong yet");

        submodule.RefreshError = "check failed";
        Assert.That(repository.IsPublishReady, Is.False, "submodule error");

        submodule.RefreshError = null;
        repository.RefreshError = "check failed";
        Assert.That(repository.IsPublishReady, Is.False, "checkout error");
    }
}

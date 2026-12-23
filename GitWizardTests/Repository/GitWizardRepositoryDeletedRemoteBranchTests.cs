using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

/// <summary>
/// A branch deleted on the remote leaves its tracking ref behind in the clone; after a fetching
/// refresh that ref no longer proves anything was pushed, and it is left where it is.
/// </summary>
[Category("Slow")]
public class GitWizardRepositoryDeletedRemoteBranchTests
{
    const string TrackingRef = "refs/remotes/origin/feature";

    static GitWizardRepository Submodule(GitWizardRepository parent, string path) =>
        parent.Submodules![GitWizardRepository.SubmoduleKey(parent.WorkingDirectory!, path)]!;

    static void AssertNotPushed(GitWizardRepository repository)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.RefreshError, Is.Null);
            Assert.That(repository.IsHeadOnRemote, Is.False);
            Assert.That(repository.IsPublishReady, Is.False);
            Assert.That(repository.LocalOnlyCommits, Is.True);
            Assert.That(repository.LocalCommitCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Refresh_WithFetch_CountsACommitOfADeletedRemoteBranchAsNotPushed()
    {
        using var scenario = FetchScenario.Create();
        FetchScenario.PushFeatureAndDetach(scenario.Superproject);
        scenario.DeleteRemoteBranch("super", "feature");
        var repository = new GitWizardRepository(scenario.Superproject);

        repository.Refresh(fetchRemotes: true);

        AssertNotPushed(repository);
        Assert.That(FetchScenario.HasRef(scenario.Superproject, TrackingRef), Is.True, "nothing is pruned");
    }

    [Test]
    public void Refresh_WithFetch_CountsASubmoduleCommitOfADeletedRemoteBranchAsNotPushed()
    {
        using var scenario = FetchScenario.Create();
        FetchScenario.PushFeatureAndDetach(scenario.Submodule);
        scenario.DeleteRemoteBranch("lib", "feature");
        var repository = new GitWizardRepository(scenario.Superproject);

        repository.Refresh(fetchRemotes: true);

        AssertNotPushed(Submodule(repository, "lib"));
        Assert.That(repository.IsPublishReady, Is.False);
    }

    [Test]
    public void Refresh_WithoutFetchAfterOne_StillCountsTheCommitAsNotPushed()
    {
        using var scenario = FetchScenario.Create();
        FetchScenario.PushFeatureAndDetach(scenario.Superproject);
        scenario.DeleteRemoteBranch("super", "feature");
        var repository = new GitWizardRepository(scenario.Superproject);
        repository.Refresh(fetchRemotes: true);

        repository.Refresh();

        AssertNotPushed(repository);
    }

    [Test]
    public void Refresh_WithFetch_WhenTheRemoteDefaultWasRenamed_ComparesWithTheBranchThatIsThere()
    {
        using var scenario = FetchScenario.Create();
        scenario.RenameRemoteDefault("super", "main", "master");
        var repository = new GitWizardRepository(scenario.Superproject);

        repository.Refresh(fetchRemotes: true);

        Assert.That(repository.RemoteDefaultBranch, Is.EqualTo("master"));
    }

    [Test]
    public void Refresh_WithFetch_DoesNotCompareASubmodulePointerWithADeletedDefaultBranch()
    {
        using var scenario = FetchScenario.Create();
        scenario.RenameRemoteDefault("lib", "main", "trunk");
        var repository = new GitWizardRepository(scenario.Superproject);

        repository.Refresh(fetchRemotes: true);

        Assert.That(repository.SubmoduleHealth["lib"].Status, Is.EqualTo(SubmoduleHealthStatus.UpstreamUnknown));
    }

    [Test]
    public void Refresh_WithFetch_IgnoresARemoteThatFetchAllSkips()
    {
        using var scenario = FetchScenario.Create();
        TempRepoFixture.RunGit(scenario.Superproject, "remote", "add", "offline", "missing.git");
        TempRepoFixture.RunGit(scenario.Superproject, "config", "remote.offline.skipFetchAll", "true");
        var repository = new GitWizardRepository(scenario.Superproject);

        repository.Refresh(fetchRemotes: true);

        Assert.That(repository.RefreshError, Is.Null);
    }

    [Test]
    public void Refresh_WithFetchAfterTheBranchIsPushedAgain_CountsItAsPushed()
    {
        using var scenario = FetchScenario.Create();
        FetchScenario.PushFeatureAndDetach(scenario.Superproject);
        scenario.DeleteRemoteBranch("super", "feature");
        var repository = new GitWizardRepository(scenario.Superproject);
        repository.Refresh(fetchRemotes: true);
        TempRepoFixture.RunGit(scenario.Superproject, "push", "-q", "origin", "HEAD:refs/heads/feature");

        repository.Refresh(fetchRemotes: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.IsHeadOnRemote, Is.True);
            Assert.That(repository.LocalCommitCount, Is.Zero);
        }
    }
}

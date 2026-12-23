using GitWizard;
using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>
/// The stale-pointer check compares the recorded gitlink against the submodule remote's default
/// branch as the remote-tracking refs have it, wherever the submodule's local branches sit
/// (git-wizard#1228).
/// </summary>
[Category("Slow")]
public class GitWizardSubmoduleStaleUpstreamTests
{
    const string SubmodulePath = "external/lib";

    static GitWizardRepository Refresh(TempRepoFixture fixture)
    {
        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();
        return repository;
    }

    static void AssertStale(GitWizardRepository repository, int commitsBehind)
    {
        Assert.That(repository.SubmoduleHealth, Does.ContainKey(SubmodulePath));
        var health = repository.SubmoduleHealth[SubmodulePath];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(health.Status, Is.EqualTo(SubmoduleHealthStatus.StaleUpstream));
            Assert.That(health.BehindUpstreamCount, Is.EqualTo(commitsBehind));
            Assert.That(repository.IsPublishReady, Is.False);
        }
    }

    static void AssertUnknown(GitWizardRepository repository)
    {
        Assert.That(repository.SubmoduleHealth, Does.ContainKey(SubmodulePath));
        var health = repository.SubmoduleHealth[SubmodulePath];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(health.Status, Is.EqualTo(SubmoduleHealthStatus.UpstreamUnknown));
            Assert.That(health.BehindUpstreamCount, Is.Zero);
            Assert.That(health.Issues, Has.One.Contains(SubmodulePath));
            Assert.That(repository.HasSubmoduleIssues, Is.True);
            Assert.That(repository.IsPublishReady, Is.False);
        }
    }

    [Test]
    public void Refresh_LocalDefaultBranchOlderThanPointer_IsStale()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddSubmoduleBehindUpstream(SubmodulePath, commitsBehind: 2,
            localDefaultBranch: LocalDefaultBranch.OlderThanPointer);

        AssertStale(Refresh(fixture), commitsBehind: 2);
    }

    [Test]
    public void Refresh_DetachedWithoutLocalDefaultBranch_IsStale()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddSubmoduleBehindUpstream(SubmodulePath, commitsBehind: 2,
            localDefaultBranch: LocalDefaultBranch.Missing);

        AssertStale(Refresh(fixture), commitsBehind: 2);
    }

    [Test]
    public void Refresh_PointerAtRemoteDefaultTip_IsHealthyDespiteAnOlderLocalDefaultBranch()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddSubmoduleBehindUpstream(SubmodulePath, commitsBehind: 0,
            localDefaultBranch: LocalDefaultBranch.OlderThanPointer);

        Assert.That(Refresh(fixture).SubmoduleHealth, Is.Empty);
    }

    [Test]
    public void Refresh_RemoteHeadNamesAnotherBranch_ComparesAgainstThatBranch()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var submoduleDirectory = fixture.AddSubmoduleBehindUpstream(SubmodulePath, commitsBehind: 2,
            localDefaultBranch: LocalDefaultBranch.Missing);
        MoveRemoteDefaultToTrunk(submoduleDirectory);

        AssertStale(Refresh(fixture), commitsBehind: 2);
    }

    [Test]
    public void Refresh_NoRemoteDefaultBranch_IsUnknown()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var submoduleDirectory = fixture.AddSubmoduleBehindUpstream(SubmodulePath, commitsBehind: 2,
            localDefaultBranch: LocalDefaultBranch.Missing);
        DeleteRemoteTrackingRefs(submoduleDirectory);

        AssertUnknown(Refresh(fixture));
    }

    [Test]
    public void Refresh_NoRemote_IsUnknownEvenWithALocalDefaultBranch()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var submoduleDirectory = fixture.AddSubmoduleBehindUpstream(SubmodulePath, commitsBehind: 2);
        TempRepoFixture.RunGit(submoduleDirectory, "remote", "remove", "origin");

        AssertUnknown(Refresh(fixture));
    }

    /// <summary>
    /// Make "trunk" the remote's default, leaving its main or master behind at the pointer.
    /// </summary>
    static void MoveRemoteDefaultToTrunk(string repositoryPath)
    {
        using var repository = new Repository(repositoryPath);
        var fetched = BaseBranchResolver.ResolveRemoteDefault(repository, "origin")!;
        var trunk = repository.Refs.Add("refs/remotes/origin/trunk", fetched.Tip.Id);
        repository.Refs.UpdateTarget(fetched.CanonicalName, repository.Head.Tip.Sha);
        repository.Refs.Add("refs/remotes/origin/HEAD", trunk.CanonicalName, allowOverwrite: true);
    }

    static void DeleteRemoteTrackingRefs(string repositoryPath)
    {
        using var repository = new Repository(repositoryPath);
        foreach (var name in repository.Refs.Select(reference => reference.CanonicalName)
                     .Where(name => name.StartsWith("refs/remotes/", StringComparison.Ordinal)).ToList())
        {
            repository.Refs.Remove(name);
        }
    }
}

using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>Submodule refresh and upstream health behavior when repository data is damaged mid-refresh.</summary>
[Category("Slow")]
public class GitWizardSubmoduleFailureTests
{
    const string SubmodulePath = "ext/lib";

    static string GitLinkSha(string repositoryPath)
    {
        using var repository = new Repository(repositoryPath);
        return repository.Index[SubmodulePath].Id.Sha;
    }

    static void RemoveLooseObject(string repositoryPath, string sha)
    {
        using var repository = new Repository(repositoryPath);
        var objectPath = Path.Combine(repository.Info.Path, "objects", sha[..2], sha[2..]);
        File.SetAttributes(objectPath, FileAttributes.Normal);
        File.Delete(objectPath);
    }

    [Test]
    public void Refresh_ChildRefreshThrows_ParentRetainsChildAndSucceeds()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddInitializedSubmodule(SubmodulePath);
        var updates = new RecordingUpdateHandler
        {
            CreatingSubmodule = (_, child) => child.RefreshClock = new ThrowingTimeProvider()
        };
        var repo = new GitWizardRepository(fixture.Path);

        repo.Refresh(updates);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.RefreshError, Is.Null);
            Assert.That(repo.Submodules!.Values.Single(), Is.Not.Null);
            Assert.That(repo.HasSubmoduleIssues, Is.False);
        }
    }

    [Test]
    public void Refresh_InvalidSubmoduleName_ContinuesToHealthPhaseWithoutAChild()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddInitializedSubmodule(SubmodulePath);
        File.WriteAllText(Path.Combine(fixture.Path, ".gitmodules"), "[submodule \"bad\0name\"]\npath = ext/lib\n");
        var observedPhases = new List<int>();
        var repo = new GitWizardRepository(fixture.Path)
        {
            PhaseObserverForTesting = observedPhases.Add
        };

        repo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(observedPhases, Does.Contain(1));
            Assert.That(repo.Submodules, Is.Null.Or.Empty);
        }
    }

    [Test]
    public void Refresh_DetachedSubmoduleWithoutAnyBranchTip_ReportsHealthyWithZeroBehind()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddSubmoduleBehindUpstream(SubmodulePath, commitsBehind: 1);
        var submoduleDirectory = Path.Combine(fixture.Path, SubmodulePath);
        using (var submodule = new Repository(submoduleDirectory))
        {
            foreach (var branch in submodule.Branches.Where(branch => !branch.IsCurrentRepositoryHead).ToList())
            {
                submodule.Branches.Remove(branch);
            }
        }

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.RefreshError, Is.Null);
            Assert.That(repo.HasSubmoduleIssues, Is.False);
            Assert.That(repo.SubmoduleHealth, Is.Empty);
        }
    }

    [Test]
    public void Refresh_GitLinkObjectDisappearsAfterChildRefresh_SkipsUpstreamComparison()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddSubmoduleBehindUpstream(SubmodulePath, commitsBehind: 1);
        var submoduleDirectory = Path.Combine(fixture.Path, SubmodulePath);
        var gitLinkSha = GitLinkSha(fixture.Path);
        var repo = new GitWizardRepository(fixture.Path)
        {
            PhaseObserverForTesting = phase =>
            {
                if (phase == 1)
                {
                    RemoveLooseObject(submoduleDirectory, gitLinkSha);
                }
            }
        };

        repo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.RefreshError, Is.Null);
            Assert.That(repo.HasSubmoduleIssues, Is.False);
            Assert.That(repo.SubmoduleHealth, Is.Empty);
        }
    }

    [Test]
    public void Refresh_DivergenceObjectDisappearsAfterChildRefresh_UpstreamFailureDoesNotFailParent()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddSubmoduleBehindUpstream(SubmodulePath, commitsBehind: 2);
        var submoduleDirectory = Path.Combine(fixture.Path, SubmodulePath);
        string parentSha;
        using (var submodule = new Repository(submoduleDirectory))
        {
            var defaultBranch = submodule.Branches.Single(branch => !branch.IsRemote);
            parentSha = defaultBranch.Tip.Parents.Single().Sha;
        }

        var repo = new GitWizardRepository(fixture.Path)
        {
            PhaseObserverForTesting = phase =>
            {
                if (phase == 1)
                {
                    RemoveLooseObject(submoduleDirectory, parentSha);
                }
            }
        };

        repo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.RefreshError, Is.Null);
            Assert.That(repo.HasSubmoduleIssues, Is.False);
            Assert.That(repo.SubmoduleHealth, Is.Empty);
        }
    }

    sealed class ThrowingTimeProvider : TimeProvider
    {
        public override long GetTimestamp() => throw new InvalidOperationException("child clock failed");
    }
}

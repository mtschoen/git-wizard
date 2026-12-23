using System.Text.Json;
using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

/// <summary>Shallow repositories bypass and discard the branch divergence cache.</summary>
[Category("Slow")]
[TestFixture]
[NonParallelizable]
public class GitWizardRepositoryBranchDivergenceCacheShallowTests : GitWizardRepositoryBranchDivergenceCacheFixture
{
    [Test]
    public void Refresh_WhenRepositoryIsShallow_BypassesCacheUntilUnshallowed()
    {
        using var origin = GitScenarioRepo.Create();
        using var shallowClone = new TempDirectory("gw-shallow-", create: false);
        CreateShallowCloneWithFeatureAtPenultimateCommit(origin, shallowClone.Path);

        var repository = new GitWizardRepository(shallowClone.Path);
        repository.Refresh();

        var featureWhileShallow = repository.Branches!.Single(branch => branch.Name == "feature");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.BranchDivergenceComputationsForTesting, Is.EqualTo(2),
                "Shallow refresh must compute both local branches.");
            Assert.That(repository.BranchDivergenceCache, Is.Null,
                "Shallow refresh must not persist branch divergence cache entries.");
            Assert.That(featureWhileShallow.AheadOfDefault, Is.EqualTo(1));
            Assert.That(featureWhileShallow.BehindDefault, Is.EqualTo(1));
            Assert.That(featureWhileShallow.IsMerged, Is.False);
            Assert.That(featureWhileShallow.MergedBy, Is.Null);
        }

        repository.Refresh();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.BranchDivergenceComputationsForTesting, Is.EqualTo(2),
                "Subsequent refresh of a shallow repository must recompute instead of hitting a cache.");
            Assert.That(repository.BranchDivergenceCache, Is.Null);
        }

        TempRepoFixture.RunGit(shallowClone.Path, "fetch", "-q", "--unshallow");
        repository.Refresh();

        var featureAfterUnshallow = repository.Branches!.Single(branch => branch.Name == "feature");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.BranchDivergenceComputationsForTesting, Is.EqualTo(2),
                "First refresh after unshallowing must recompute against the full commit graph.");
            Assert.That(repository.BranchDivergenceCache, Has.Count.EqualTo(2),
                "Once unshallowed, refresh must persist the branch divergence cache.");
            Assert.That(featureAfterUnshallow.AheadOfDefault, Is.Zero);
            Assert.That(featureAfterUnshallow.BehindDefault, Is.EqualTo(1));
            Assert.That(featureAfterUnshallow.IsMerged, Is.True);
            Assert.That(featureAfterUnshallow.MergedBy, Is.EqualTo(MergedBy.Ancestor));
        }

        repository.Refresh();
        var featureCachedAfterUnshallow = repository.Branches!.Single(branch => branch.Name == "feature");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.BranchDivergenceComputationsForTesting, Is.Zero,
                "Subsequent refresh of an unshallowed repository with unchanged tips must hit the cache.");
            Assert.That(repository.BranchDivergenceCache, Has.Count.EqualTo(2));
            Assert.That(featureCachedAfterUnshallow.AheadOfDefault, Is.Zero);
            Assert.That(featureCachedAfterUnshallow.BehindDefault, Is.EqualTo(1));
            Assert.That(featureCachedAfterUnshallow.MergedBy, Is.EqualTo(MergedBy.Ancestor));
        }
    }

    [Test]
    public async Task Refresh_WhenDeserializedReportHasCacheForShallowRepository_DiscardsCacheAndRecomputes()
    {
        using var directory = new TempDirectory();
        using var origin = GitScenarioRepo.Create();
        using var shallowClone = new TempDirectory("gw-shallow-", create: false);
        CreateShallowCloneWithFeatureAtPenultimateCommit(origin, shallowClone.Path);
        var mainSha = origin.Sha("main");
        var featureSha = origin.Sha("feature");

        var seededReport = new GitWizardReport();
        seededReport.Repositories[shallowClone.Path] = new GitWizardRepository(shallowClone.Path)
        {
            BranchDivergenceCache =
            [
                new BranchDivergenceCacheEntry
                {
                    BranchTipSha = mainSha,
                    ComparisonTipSha = mainSha,
                    BaseTipSha = mainSha,
                    Ahead = 0,
                    Behind = 0,
                    MergedBy = MergedBy.Ancestor
                },
                new BranchDivergenceCacheEntry
                {
                    BranchTipSha = featureSha,
                    ComparisonTipSha = mainSha,
                    BaseTipSha = mainSha,
                    Ahead = 0,
                    Behind = 1,
                    MergedBy = MergedBy.Ancestor
                }
            ]
        };

        var reportPath = Path.Combine(directory.Path, "report.json");
        await seededReport.SaveAsync(reportPath);

        var deserialized = JsonSerializer.Deserialize<GitWizardReport>(await File.ReadAllTextAsync(reportPath))!;
        Assert.That(deserialized.Repositories[shallowClone.Path].BranchDivergenceCache, Has.Count.EqualTo(2));

        deserialized.Refresh([shallowClone.Path], allBranches: true);
        var refreshedRepository = deserialized.Repositories[shallowClone.Path];
        var feature = refreshedRepository.Branches!.Single(branch => branch.Name == "feature");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refreshedRepository.BranchDivergenceCache, Is.Null,
                "Refreshing a shallow repository must discard any cached divergence entries carried from a report.");
            Assert.That(refreshedRepository.BranchDivergenceComputationsForTesting, Is.EqualTo(2),
                "Refreshing a shallow repository must recompute divergence instead of consuming cached entries.");
            Assert.That(feature.AheadOfDefault, Is.EqualTo(1));
            Assert.That(feature.BehindDefault, Is.EqualTo(1));
            Assert.That(feature.IsMerged, Is.False);
            Assert.That(feature.MergedBy, Is.Null);
        }
    }

    static void CreateShallowCloneWithFeatureAtPenultimateCommit(GitScenarioRepo origin, string shallowClonePath)
    {
        origin.Commit("second.txt", "second", "second commit");
        origin.Git("branch", "feature");
        origin.Commit("third.txt", "third", "third commit");

        var originUri = $"file://{origin.Path.Replace('\\', '/')}";
        TempRepoFixture.RunGit(
            TempDirectory.SystemTempPath,
            "clone",
            "-q",
            "--depth=1",
            "--no-single-branch",
            originUri,
            shallowClonePath);
        TempRepoFixture.RunGit(shallowClonePath, "branch", "feature", "origin/feature");
    }
}

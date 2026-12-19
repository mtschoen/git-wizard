using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

public class RepositorySweepReportTests
{
    [Test]
    public void Scan_CleanPushedRepository_HasNoFindings()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();

        var report = RepositorySweepReport.Scan([fixture.Path]);

        var item = report.Repositories.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.SchemaVersion, Is.EqualTo("1.0"));
            Assert.That(item.Path, Is.EqualTo(fixture.Path));
            Assert.That(item.DirtyTrackedFiles, Is.Empty);
            Assert.That(item.UnpushedBranches, Is.Empty);
            Assert.That(item.StashCount, Is.Zero);
            Assert.That(item.Error, Is.Null);
        }
    }

    [Test]
    public void Scan_DirtyRepository_IncludesTrackedAndStagedButNotUntrackedFiles()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.ModifyTrackedFile("README.md");
        fixture.AddUntrackedFile("scratch.txt");
        fixture.AddStagedFile("added.txt");

        var item = RepositorySweepReport.Scan([fixture.Path]).Repositories.Single();

        Assert.That(item.DirtyTrackedFiles, Is.EqualTo(["README.md", "added.txt"]));
    }

    [Test]
    [Category("Slow")]
    public void Scan_SplitIndexReportsDirtyTrackedFiles_Issue1178()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var child = fixture.AddInitializedSubmodule("external/dep");
        fixture.AppendCommit("M  original.txt");
        TempRepoFixture.RunGit(fixture.Path, "mv", "--", "M  original.txt", "renamed.txt");
        fixture.ModifyTrackedFile("README.md");
        fixture.AddStagedFile("added.txt");
        fixture.AddUntrackedFile("scratch.txt");
        File.WriteAllText(Path.Combine(child, "lib.txt"), "dirty submodule");
        TempRepoFixture.RunGit(fixture.Path, "update-index", "--split-index");

        var item = RepositorySweepReport.Scan([fixture.Path]).Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Error, Is.Null);
            Assert.That(item.DirtyTrackedFiles, Is.EqualTo(["README.md", "added.txt", "external/dep", "renamed.txt"]));
        }
    }

    [Test]
    public void Scan_LocalBranches_CountsOnlyCommitsAbsentFromEveryRemote()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();
        fixture.AddBranchAtHead("remote-known");
        fixture.CommitOnNewBranch("feature/local", "feature.txt");
        fixture.AppendCommit("main-local.txt");
        using var repository = new Repository(fixture.Path);
        var defaultBranchName = repository.Head.FriendlyName;

        var item = RepositorySweepReport.Scan([fixture.Path]).Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.UnpushedBranches.Select(branch => branch.Name),
                    Is.EqualTo(new[] { "feature/local", defaultBranchName }.Order(StringComparer.Ordinal)));
            Assert.That(item.UnpushedBranches, Has.All.Property(nameof(UnpushedBranchInfo.CommitCount)).EqualTo(1));
        }
        Assert.That(item.UnpushedBranches.Select(branch => branch.Name), Does.Not.Contain("remote-known"));
    }

    [Test]
    public void Scan_RepositoryWithStash_ReportsStashCount()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.ModifyTrackedFile("README.md");
        fixture.StashTrackedChanges();

        var item = RepositorySweepReport.Scan([fixture.Path]).Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.DirtyTrackedFiles, Is.Empty);
            Assert.That(item.StashCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Scan_MultiplePaths_SortsRecordsAndIsolatesInvalidRepositoryError()
    {
        using var first = TempRepoFixture.CreateWithInitialCommit();
        using var second = TempRepoFixture.CreateWithInitialCommit();
        using var invalidDir = new TempDirectory("gw-missing-", create: false);
        var invalid = invalidDir.Path;
        var paths = new[] { second.Path, invalid, first.Path };

        var report = RepositorySweepReport.Scan(paths);

        Assert.That(report.Repositories.Select(item => item.Path),
            Is.EqualTo(paths.Order(StringComparer.Ordinal)));
        var invalidItem = report.Repositories.Single(item => item.Path == invalid);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(invalidItem.Error, Is.Not.Empty);
            Assert.That(invalidItem.DirtyTrackedFiles, Is.Empty);
            Assert.That(invalidItem.UnpushedBranches, Is.Empty);
            Assert.That(invalidItem.StashCount, Is.Zero);
        }
    }

    [TestCase(
        "repository path 'fixture/.git' is not owned by current user",
        "ownership-blocked: needs safe.directory",
        TestName = "ScanRepository_OwnershipBlocked_ReportsStableError_Issue781")]
    [TestCase(
        "Path 'fixture' doesn't point at a valid Git repository or workdir.",
        "Path 'fixture' doesn't point at a valid Git repository or workdir.",
        TestName = "ScanRepository_BrokenCheckout_PreservesDiagnostic")]
    public void ScanRepository_OpenFailure_ClassifiesOwnershipError(string diagnostic, string expectedError)
    {
        var item = RepositorySweepReport.ScanRepository(
            "fixture",
            _ => throw new LibGit2SharpException(diagnostic));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Path, Is.EqualTo("fixture"));
            Assert.That(item.Error, Is.EqualTo(expectedError));
            Assert.That(item.DirtyTrackedFiles, Is.Empty);
            Assert.That(item.UnpushedBranches, Is.Empty);
            Assert.That(item.StashCount, Is.Zero);
        }
    }
}

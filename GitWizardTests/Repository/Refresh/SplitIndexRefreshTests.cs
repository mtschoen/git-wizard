using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

[Category("Slow")]
public class SplitIndexRefreshTests
{
    const string SubmodulePath = "external/dep";

    [Test]
    public void Issue1173_RefreshCountsStagedFile()
    {
        using var fixture = CreateRepositoryWithSubmodule();
        EnableSplitIndex(fixture);
        fixture.AddStagedFile("staged.txt");
        using (var native = new Repository(fixture.Path))
        {
            try
            {
                TestContext.Out.WriteLine($"Native index count: {native.Index.Count}");
            }
            catch (LibGit2SharpException exception)
            {
                TestContext.Out.WriteLine($"Native index open: {exception.Message}");
            }
        }

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.RefreshError, Is.Null);
            Assert.That(repository.HasPendingChanges, Is.True);
            Assert.That(repository.NumberOfPendingChanges, Is.EqualTo(1));
        }
    }

    [Test]
    public void Issue1173_RefreshIncludesInitializedChild()
    {
        using var fixture = CreateRepositoryWithSubmodule();
        EnableSplitIndex(fixture);
        File.WriteAllText(Path.Combine(fixture.Path, SubmodulePath, "untracked.txt"), "child change");

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.RefreshError, Is.Null);
            Assert.That(repository.Submodules?.Values.Single()?.HasPendingChanges, Is.True);
            Assert.That(repository.NumberOfPendingChanges, Is.EqualTo(1));
        }
    }

    [Test]
    public void Issue1173_RefreshReportsWrongRefAndUndeclaredGitlink()
    {
        using var fixture = CreateRepositoryWithSubmodule();
        fixture.AddGitlinkWithoutGitmodules("external/orphan");
        EnableSplitIndex(fixture);
        fixture.AdvanceSubmoduleCommit(SubmodulePath);

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.RefreshError, Is.Null);
            Assert.That(repository.SubmoduleHealth.GetValueOrDefault(SubmodulePath)?.Status,
                Is.EqualTo(SubmoduleHealthStatus.WrongRef));
            Assert.That(repository.SubmoduleHealth.GetValueOrDefault("external/orphan")?.Status,
                Is.EqualTo(SubmoduleHealthStatus.MissingFromGitmodules));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Issue1173_RefreshCountsStagedGitlinkChange(bool removed)
    {
        using var fixture = CreateRepositoryWithSubmodule();
        EnableSplitIndex(fixture);
        if (removed)
        {
            TempRepoFixture.RunGit(fixture.Path, "update-index", "--force-remove", SubmodulePath);
        }
        else
        {
            fixture.AdvanceSubmoduleCommit(SubmodulePath);
            TempRepoFixture.RunGit(fixture.Path, "add", "--", SubmodulePath);
        }

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.RefreshError, Is.Null);
            Assert.That(repository.NumberOfPendingChanges, Is.EqualTo(1));
            Assert.That(repository.HasSubmoduleIssues, Is.EqualTo(removed));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Issue1173_RefreshDistinguishesStaleStatDataFromEdits(bool edited)
    {
        using var fixture = CreateRepositoryWithSubmodule();
        var path = Path.Combine(fixture.Path, "README.md");
        File.SetLastWriteTimeUtc(path, FixedTime.Utc);
        TempRepoFixture.RunGit(fixture.Path, "update-index", "--refresh");
        EnableSplitIndex(fixture);
        using (var native = new Repository(fixture.Path))
        {
            var sharedIndex = GitCli.RunStatus(native, "rev-parse", "--shared-index-path");
            Assert.That(sharedIndex.Output.Trim(), Does.Contain("sharedindex."));
        }

        if (edited)
        {
            File.WriteAllText(path, "real content change");
        }

        File.SetLastWriteTimeUtc(path, FixedTime.Utc.AddHours(-1));
        var repository = new GitWizardRepository(fixture.Path)
        {
            StatusTimeSeconds = 2,
            RefreshClock = new RecordedTimestampClock(0, 0, 2, 2)
        };

        repository.Refresh();

        RepositoryIndexRefreshReason? expectedReason = edited ? null : RepositoryIndexRefreshReason.StaleIndex;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.RefreshError, Is.Null);
            Assert.That(repository.StatusTimeSeconds, Is.EqualTo(2));
            Assert.That(repository.IndexRefreshReason, Is.EqualTo(expectedReason));
            Assert.That(repository.HasPendingChanges, Is.EqualTo(edited));
        }
    }

    static TempRepoFixture CreateRepositoryWithSubmodule()
    {
        var fixture = TempRepoFixture.CreateWithInitialCommit();
        try
        {
            fixture.AddInitializedSubmodule(SubmodulePath);
            return fixture;
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    static void EnableSplitIndex(TempRepoFixture fixture) =>
        TempRepoFixture.RunGit(fixture.Path, "update-index", "--split-index");
}

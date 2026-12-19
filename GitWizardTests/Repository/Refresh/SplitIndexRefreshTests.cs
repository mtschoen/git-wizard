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
            LibGit2SharpException? refusal = null;
            try
            {
                _ = native.Index.Count;
            }
            catch (LibGit2SharpException exception)
            {
                refusal = exception;
            }

            Assert.That(refusal, Is.TypeOf<LibGit2SharpException>()
                .With.Property(nameof(Exception.Message)).EqualTo("unsupported mandatory extension: 'link'"));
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
    public void Issue1178_RefreshMatchesDeclaredGitlinkIgnoringCase()
    {
        using var fixture = CreateRepositoryWithSubmodule();
        const string declaredPath = "External/Dep";
        TempRepoFixture.RunGit(fixture.Path, "config", "core.ignorecase", "true");
        TempRepoFixture.RunGit(fixture.Path, "config", "-f", ".gitmodules", $"submodule.{SubmodulePath}.path", declaredPath);
        TempRepoFixture.RunGit(fixture.Path, "add", ".gitmodules");
        TempRepoFixture.RunGit(fixture.Path, "-c", "user.name=Test", "-c", "user.email=test@example.com",
            "commit", "-m", "change declared submodule path casing");
        using var child = new Repository(Path.Combine(fixture.Path, SubmodulePath));
        var expectedCommit = child.Head.Tip.Sha;
        fixture.AdvanceSubmoduleCommit(SubmodulePath);
        EnableSplitIndex(fixture);

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        var health = repository.SubmoduleHealth.GetValueOrDefault(declaredPath);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.RefreshError, Is.Null);
            Assert.That(repository.HasPendingChanges, Is.True);
            Assert.That(repository.NumberOfPendingChanges, Is.EqualTo(1));
            Assert.That(repository.SubmoduleHealth.Keys, Is.EqualTo([SubmodulePath]));
            Assert.That(health?.Status, Is.EqualTo(SubmoduleHealthStatus.WrongRef));
            Assert.That(health?.ExpectedCommitSha, Is.EqualTo(expectedCommit));
        }
    }

    [Test]
    public void Issue1178_RefreshDoesNotCountConflictedGitlinkAsStagedRemoval()
    {
        using var fixture = CreateRepositoryWithSubmodule();
        fixture.AdvanceSubmoduleCommit(SubmodulePath);
        TempRepoFixture.RunGit(fixture.Path, "add", "--", SubmodulePath);
        TempRepoFixture.RunGit(fixture.Path, "-c", "user.name=Test", "-c", "user.email=test@example.com",
            "commit", "-m", "advance gitlink");
        TempRepoFixture.RunGit(fixture.Path, "read-tree", "-i", "-m", "HEAD~2", "HEAD", "HEAD~1");
        EnableSplitIndex(fixture);

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.RefreshError, Is.Null);
            Assert.That(repository.HasPendingChanges, Is.True);
            Assert.That(repository.NumberOfPendingChanges, Is.Zero);
            Assert.That(repository.SubmoduleHealth, Does.Not.ContainKey(SubmodulePath));
        }
    }

    [Test]
    public void Issue1178_RefreshIncludesDeclaredCheckoutWithNoRecordedGitlink()
    {
        using var fixture = CreateRepositoryWithSubmodule();
        TempRepoFixture.RunGit(fixture.Path, "update-index", "--force-remove", SubmodulePath);
        TempRepoFixture.RunGit(fixture.Path, "-c", "user.name=Test", "-c", "user.email=test@example.com",
            "commit", "-m", "remove gitlink but keep declaration");
        EnableSplitIndex(fixture);
        fixture.ModifyTrackedFile(Path.Combine(SubmodulePath, "lib.txt"));

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.RefreshError, Is.Null);
            Assert.That(repository.Submodules?.Values.Single()?.HasPendingChanges, Is.True);
            Assert.That(repository.SubmoduleHealth.GetValueOrDefault(SubmodulePath)?.Status,
                Is.EqualTo(SubmoduleHealthStatus.MissingFromIndex));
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

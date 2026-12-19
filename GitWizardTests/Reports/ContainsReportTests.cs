using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

[TestFixture]
public class ContainsReportTests
{
    [Test]
    public void Scan_SeveralArguments_ListsOnlyRepositoriesHoldingEachObject()
    {
        using var first = GitScenarioRepo.Create();
        using var second = GitScenarioRepo.Create();
        first.Commit("first.txt", "first", "first change");
        second.Commit("second.txt", "second", "second change");
        var shared = first.Sha("main");
        var absent = second.Sha("main");

        var report = ContainsReport.Scan([first.Path, second.Path], [shared, absent]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Requested, Is.EqualTo([shared, absent]));
            Assert.That(report.Results[0].Repositories.Single().Path, Is.EqualTo(first.Path));
            Assert.That(report.Results[0].Repositories.Single().Sha, Is.EqualTo(shared));
            Assert.That(report.Results[0].Repositories.Single().Branches, Does.Contain("main"));
            Assert.That(report.Results[1].Repositories.Single().Path, Is.EqualTo(second.Path));
        }
    }

    [Test]
    public void Scan_AbsentObject_DoesNotSpawnGitProcess()
    {
        using var repository = GitScenarioRepo.Create();
        var absent = new string('a', 40);
        var calls = 0;

        var report = ContainsReport.Scan([repository.Path], [absent], (_, _) =>
        {
            calls++;
            return new GitCliResult(true, string.Empty);
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls, Is.Zero);
            Assert.That(report.Results.Single().Repositories, Is.Empty);
        }
    }

    [Test]
    public void Scan_RefName_IsResolvedIndependentlyPerRepository()
    {
        using var first = GitScenarioRepo.Create();
        using var second = GitScenarioRepo.Create();
        second.Commit("second.txt", "second", "different history");

        var report = ContainsReport.Scan([first.Path, second.Path], ["main"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Results.Single().Repositories, Has.Count.EqualTo(2));
            Assert.That(report.Results.Single().Repositories.Select(item => item.Sha).Distinct().Count(), Is.EqualTo(2));
        }
    }

    [Test]
    public void Scan_CommitOnlyOnTag_ListsNoBranches()
    {
        using var repository = GitScenarioRepo.Create();
        repository.NewBranch("topic");
        repository.Commit("topic.txt", "topic", "topic change");
        var sha = repository.Sha("HEAD");
        repository.Git("tag", "kept", sha);
        repository.Checkout("main");
        repository.Git("branch", "-D", "topic");

        var item = ContainsReport.Scan([repository.Path], [sha]).Results.Single().Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Branches, Is.Empty);
            Assert.That(item.BranchWalk, Is.EqualTo("complete"));
        }
    }

    [Test]
    public void Scan_PresentBlob_ListsObjectWithoutBranchWalk()
    {
        using var repository = GitScenarioRepo.Create();
        var blob = repository.Sha("HEAD:base.txt");
        var calls = 0;

        var item = ContainsReport.Scan([repository.Path], [blob], (_, _) =>
        {
            calls++;
            return new GitCliResult(true, "main\n");
        }).Results.Single().Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls, Is.Zero);
            Assert.That(item.Sha, Is.EqualTo(blob));
            Assert.That(item.Branches, Is.Empty);
            Assert.That(item.BranchWalk, Is.EqualTo("complete"));
        }
    }

    [Test]
    public void Scan_UnresolvableRevisionAndInvalidPath_AreOmitted()
    {
        using var repository = GitScenarioRepo.Create();
        using var invalidPath = new TempDirectory();

        var report = ContainsReport.Scan([repository.Path, invalidPath.Path], ["missing-revision"]);

        Assert.That(report.Results.Single().Repositories, Is.Empty);
    }

    [Test]
    public void Scan_WorktreesShareObjectStoreAndListSharedBy()
    {
        using var repository = GitScenarioRepo.Create();
        repository.NewBranch("linked");
        repository.Checkout("main");
        using var worktreeDirectory = new TempDirectory("aaaa-", create: false);
        repository.Git("worktree", "add", "-q", worktreeDirectory.Path, "linked");
        var worktree = worktreeDirectory.Path;
        var sha = repository.Sha("main");

        var item = ContainsReport.Scan([worktree, repository.Path], [sha])
            .Results.Single().Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Path, Is.EqualTo(repository.Path));
            Assert.That(item.SharedBy.Single(), Is.EqualTo(worktree));
            Assert.That(item.Branches, Is.EquivalentTo(["linked", "main"]));
        }
    }

    [Test]
    public void Scan_InitializedSubmodule_PrefersCheckoutPathOverModuleDirectory()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        var submodule = repository.AddInitializedSubmodule("external/sub");
        string sha;
        using (var git = new Repository(submodule))
        {
            sha = git.Head.Tip.Sha;
        }

        var item = ContainsReport.Scan(ModuleDirectories.Expand([repository.Path, submodule]), [sha])
            .Results.Single().Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Path, Is.EqualTo(submodule));
            Assert.That(item.SharedBy, Is.Empty);
            Assert.That(item.Sha, Is.EqualTo(sha));
        }
    }

    [Test]
    public void Scan_OrphanModuleDirectory_ReportsContainedCommit()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        var submodule = repository.AddInitializedSubmodule("external/sub");
        string sha;
        string branch;
        using (var git = new Repository(submodule))
        {
            sha = git.Head.Tip.Sha;
            branch = git.Head.FriendlyName;
        }
        var module = Path.Combine(repository.Path, ".git", "modules", "external", "sub");
        Directory.Delete(submodule, recursive: true);

        var report = ContainsReport.Scan(ModuleDirectories.Expand([repository.Path]), [sha]);
        var item = report.Results.Single().Repositories.Single(entry => entry.Path == module);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Sha, Is.EqualTo(sha));
            Assert.That(item.Branches, Does.Contain(branch));
            Assert.That(item.BranchWalk, Is.EqualTo("complete"));
        }
    }

    [Test]
    public void Scan_OrphanModuleDirectory_UnresolvableRevisionAndBlob_AreHandled()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        var submodule = repository.AddInitializedSubmodule("external/sub");
        string blob;
        using (var git = new Repository(submodule))
        {
            blob = git.Head.Tip.Tree.Single().Target.Sha;
        }
        var module = Path.Combine(repository.Path, ".git", "modules", "external", "sub");
        Directory.Delete(submodule, recursive: true);

        var absent = new string('a', 40);
        var report = ContainsReport.Scan(ModuleDirectories.Expand([repository.Path]), ["missing-revision", blob, absent, "HEAD"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Results[0].Repositories, Is.Empty);
            Assert.That(report.Results[2].Repositories, Is.Empty);
            Assert.That(report.Results[3].Repositories.Single(entry => entry.Path == module).BranchWalk,
                Is.EqualTo("complete"));
            var item = report.Results[1].Repositories.Single();
            Assert.That(item.Path, Is.EqualTo(module));
            Assert.That(item.Sha, Is.EqualTo(blob));
            Assert.That(item.Branches, Is.Empty);
        }
    }

    [TestCase("timeout")]
    [TestCase("failed")]
    [TestCase("timeout-exception")]
    [TestCase("failed-exception")]
    public void Scan_BranchWalkFailure_IsExplicit(string expected)
    {
        using var repository = GitScenarioRepo.Create();
        var sha = repository.Sha("main");

        var item = ContainsReport.Scan([repository.Path], [sha], (_, _) =>
        {
            if (expected == "timeout-exception")
            {
                throw new TimeoutException("branch walk timed out");
            }

            if (expected == "failed-exception")
            {
                throw new InvalidOperationException("branch walk failed");
            }

            return new GitCliResult(false, string.Empty, expected == "timeout");
        }).Results.Single().Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.BranchWalk, Is.EqualTo(expected.StartsWith("timeout", StringComparison.Ordinal) ? "timeout" : "failed"));
            Assert.That(item.Error, Is.Not.Empty);
        }
    }

    [Test]
    public void Scan_DoesNotChangeGitFiles()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        string sha;
        using (var git = new Repository(repository.Path))
        {
            sha = git.Head.Tip.Sha;
        }

        var gitDirectory = Path.Combine(repository.Path, ".git");
        var before = SnapshotGitFiles(gitDirectory);
        var report = ContainsReport.Scan([repository.Path], [sha]);
        var after = SnapshotGitFiles(gitDirectory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Results.Single().Repositories, Has.Count.EqualTo(1));
            Assert.That(after, Is.EqualTo(before), () =>
                $"Removed .git files: {string.Join(", ", before.Keys.Except(after.Keys).Order(StringComparer.Ordinal))}\n" +
                $"Added .git files: {string.Join(", ", after.Keys.Except(before.Keys).Order(StringComparer.Ordinal))}");
        }
    }

    static Dictionary<string, (long Length, DateTime WriteTime)> SnapshotGitFiles(string gitDirectory) =>
        Directory.EnumerateFiles(gitDirectory, "*", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetRelativePath(gitDirectory, file), file =>
            {
                var info = new FileInfo(file);
                return (info.Length, info.LastWriteTimeUtc);
            }, StringComparer.Ordinal);
}

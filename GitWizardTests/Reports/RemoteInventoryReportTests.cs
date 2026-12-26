using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

[TestFixture]
[NonParallelizable]
public class RemoteInventoryReportTests
{
    [Test]
    public void Scan_GlobAndRegexMatchCredentialStrippedFetchAndPushUrls()
    {
        using var repository = GitScenarioRepo.Create();
        using (var git = new Repository(repository.Path))
        {
            using var remote = git.Network.Remotes.Add("origin", "https://user:secret@Forge.Example/Team/Project.git");
            git.Network.Remotes.Update(remote.Name, updater => updater.PushUrl = "https://push.example/elsewhere.git");
            git.Network.Remotes.Add("other", "https://forge.invalid/unrelated.git");
        }

        var report = RemoteInventoryReport.Scan([repository.Path], "*/team/*");

        var item = report.Repositories.Single();
        var remoteItem = item.Remotes.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(remoteItem.Url, Is.EqualTo("https://forge.example/Team/Project.git"));
            Assert.That(remoteItem.PushUrl, Is.EqualTo("https://push.example/elsewhere.git"));
            Assert.That(report.MatchKind, Is.EqualTo("glob"));
            Assert.That(item.CurrentBranch, Is.EqualTo("main"));
            Assert.That(item.Dirty, Is.False);
        }

        var pushReport = RemoteInventoryReport.Scan([repository.Path], "PUSH[.]example", matchRegex: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pushReport.MatchKind, Is.EqualTo("regex"));
            Assert.That(pushReport.Repositories.Single().Remotes.Single().Name, Is.EqualTo("origin"));
        }
    }

    [Test]
    public void Scan_BlankMatchPattern_ListsEveryRemote()
    {
        using var repository = GitScenarioRepo.Create();
        repository.Git("remote", "add", "origin", "https://forge.invalid/team/project.git");

        var report = RemoteInventoryReport.Scan([repository.Path], "  ");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.MatchPattern, Is.EqualTo("*"));
            Assert.That(report.Repositories.Single().Remotes.Single().Name, Is.EqualTo("origin"));
        }
    }

    [Test]
    public void Scan_LinkedWorktree_HasOwnBranchAndTrackedDirtyState()
    {
        using var repository = GitScenarioRepo.Create();
        repository.Git("remote", "add", "origin", "https://forge.invalid/team/project.git");
        repository.NewBranch("linked");
        repository.Checkout("main");
        var worktree = repository.AddWorktree("linked");
        File.AppendAllText(Path.Combine(worktree, "base.txt"), "changed");
        File.WriteAllText(Path.Combine(worktree, "untracked.txt"), "ignored");

        var report = RemoteInventoryReport.Scan(RepositoryInventory.ExpandAllClonePaths([repository.Path]));

        var item = report.Repositories.Single(entry => entry.Path == worktree);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Kind, Is.EqualTo("worktree"));
            Assert.That(item.CurrentBranch, Is.EqualTo("linked"));
            Assert.That(item.Dirty, Is.True);
        }
    }

    [Test]
    public void Scan_DetachedAndBareRepositories_ReportBranchAndDirtyCorrectly()
    {
        using var repository = GitScenarioRepo.Create();
        var bare = repository.AddOrigin();
        using (var bareRepository = new Repository(bare))
        {
            bareRepository.Network.Remotes.Add("upstream", "https://forge.invalid/team/bare.git");
        }
        repository.Git("checkout", "--detach", "main");

        var report = RemoteInventoryReport.Scan([repository.Path, bare]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Repositories.Single(item => item.Path == repository.Path).CurrentBranch, Is.Null);
            var bareItem = report.Repositories.Single(item => item.Path == bare);
            Assert.That(bareItem.CurrentBranch, Is.EqualTo("main"));
            Assert.That(bareItem.Dirty, Is.Null);
        }
    }

    [Test]
    public void Scan_InitializedSubmodule_ReportsCleanAndDirtyTrackedChanges()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        var submodule = repository.AddInitializedSubmodule("external/sub");
        File.WriteAllText(Path.Combine(submodule, "untracked.txt"), "ignored");

        var cleanItem = RemoteInventoryReport.Scan([submodule]).Repositories.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cleanItem.Kind, Is.EqualTo("submodule"));
            Assert.That(cleanItem.Dirty, Is.False);
            Assert.That(cleanItem.Error, Is.Null);
        }

        var tracked = Directory.EnumerateFiles(submodule).First(file => !file.EndsWith("untracked.txt", StringComparison.Ordinal) && !file.EndsWith(".git", StringComparison.Ordinal));
        File.AppendAllText(tracked, "changed");

        var dirtyItem = RemoteInventoryReport.Scan([submodule]).Repositories.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dirtyItem.Kind, Is.EqualTo("submodule"));
            Assert.That(dirtyItem.Dirty, Is.True);
            Assert.That(dirtyItem.Error, Is.Null);
        }
    }

    [Test]
    public void Scan_BareRepositoryUnderModulesFolder_IsClassifiedAsRepository()
    {
        using var temp = new TempDirectory();
        var barePath = Path.Combine(temp.Path, "modules", "project.git");
        Repository.Init(barePath, isBare: true);
        using (var bareRepository = new Repository(barePath))
        {
            bareRepository.Network.Remotes.Add("origin", "https://forge.invalid/team/project.git");
        }

        var item = RemoteInventoryReport.Scan([barePath]).Repositories.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Kind, Is.EqualTo("repository"));
            Assert.That(item.Dirty, Is.Null);
        }
    }

    [Test]
    public void Scan_OrphanModuleDirectory_HasNoWorkingTreeDirtyState()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        var submodule = repository.AddInitializedSubmodule("external/sub");
        var module = Path.Combine(repository.Path, ".git", "modules", "external", "sub");
        using (var git = new Repository(module))
        {
            git.Config.Set("remote.origin.pushurl", "https://user:secret@push.example/team/project.git");
        }
        Directory.Delete(submodule, recursive: true);

        var item = RemoteInventoryReport.Scan(ModuleDirectories.Expand([repository.Path]))
            .Repositories.Single(entry => entry.Path == module);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Kind, Is.EqualTo("module-directory"));
            Assert.That(item.Error, Is.Null);
            Assert.That(item.Dirty, Is.Null);
            Assert.That(item.Remotes, Has.Count.EqualTo(1));
            Assert.That(item.Remotes.Single().PushUrl, Is.EqualTo("https://push.example/team/project.git"));
        }
    }

    [Test]
    public void Scan_OrphanModuleDirectoryWithoutMatchingRemote_IsOmitted()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        var submodule = repository.AddInitializedSubmodule("external/sub");
        var module = Path.Combine(repository.Path, ".git", "modules", "external", "sub");
        Directory.Delete(submodule, recursive: true);

        var report = RemoteInventoryReport.Scan(ModuleDirectories.Expand([repository.Path]), "no-match");

        Assert.That(report.Repositories.SingleOrDefault(item => item.Path == module), Is.Null);
    }

    [Test]
    public void Scan_ValidModuleDirectory_HasNoWorkingTreeDirtyState()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        repository.AddInitializedSubmodule("external/sub");
        var module = Path.Combine(repository.Path, ".git", "modules", "external", "sub");

        var item = RemoteInventoryReport.Scan(ModuleDirectories.Expand([repository.Path]))
            .Repositories.Single(entry => entry.Path == module);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Kind, Is.EqualTo("module-directory"));
            Assert.That(item.Dirty, Is.Null);
        }
    }

    [Test]
    public void Scan_MalformedRepositoryConfiguration_ReportsErrorInsteadOfAborting()
    {
        using var repository = GitScenarioRepo.Create();
        repository.Git("remote", "add", "origin", "https://forge.invalid/team/project.git");
        File.WriteAllText(Path.Combine(repository.Path, ".git", "config"), "[broken");

        var report = RemoteInventoryReport.Scan([repository.Path]);

        Assert.That(report.Repositories.Single().Error, Is.Not.Empty);
    }

    [Test]
    public void Scan_StatusFailure_ReportsErrorWithoutDroppingMatch()
    {
        using var repository = GitScenarioRepo.Create();
        repository.Git("remote", "add", "origin", "https://forge.invalid/team/project.git");
        var calls = 0;

        var report = RemoteInventoryReport.Scan([repository.Path], "*", false, runGit: (_, _) =>
        {
            calls++;
            return new GitCliResult(false, string.Empty);
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(report.Repositories.Single().Error, Is.Not.Empty);
        }
    }

    [Test]
    public void Scan_UnreadableRepository_ReportsErrorInsteadOfAborting()
    {
        using var repository = GitScenarioRepo.Create();
        repository.Git("remote", "add", "origin", "https://forge.invalid/team/project.git");
        using var denied = DeniedDirectory.Deny(Path.Combine(repository.Path, ".git"));

        var report = RemoteInventoryReport.Scan([repository.Path]);

        var item = report.Repositories.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Path, Is.EqualTo(repository.Path));
            Assert.That(item.Error, Is.Not.Empty);
        }
    }

    [Test]
    public void Scan_NonRepositories_AreOmitted()
    {
        using var temp = new TempDirectory();
        var plainDirectory = Path.Combine(temp.Path, "plain");
        Directory.CreateDirectory(plainDirectory);
        var nonexistentDirectory = Path.Combine(temp.Path, "missing");

        var emptyGitParent = Path.Combine(temp.Path, "empty-git-dir");
        Directory.CreateDirectory(Path.Combine(emptyGitParent, ".git"));

        var danglingGitFileParent = Path.Combine(temp.Path, "dangling-git-file");
        Directory.CreateDirectory(danglingGitFileParent);
        File.WriteAllText(Path.Combine(danglingGitFileParent, ".git"), "gitdir: nonexistent");

        var report = RemoteInventoryReport.Scan([plainDirectory, nonexistentDirectory, " ", string.Empty, emptyGitParent, danglingGitFileParent]);

        Assert.That(report.Repositories, Is.Empty);
    }

    [Test]
    [Category("OsSpecific")]
    public void Scan_NonTraversableGitDirectoryOnUnix_ReportsErrorInsteadOfOmitting()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix file mode bits are not enforced on Windows.");
            return;
        }

        using var repository = GitScenarioRepo.Create();
        repository.Git("remote", "add", "origin", "https://forge.invalid/team/project.git");
        var gitPath = Path.Combine(repository.Path, ".git");
        var originalMode = File.GetUnixFileMode(gitPath);
        File.SetUnixFileMode(gitPath, UnixFileMode.UserRead);
        try
        {
            var blocked = false;
            try
            {
                using var _ = File.OpenRead(Path.Combine(gitPath, "HEAD"));
            }
            catch (UnauthorizedAccessException)
            {
                blocked = true;
            }

            if (!blocked)
            {
                Assert.Ignore("This process can traverse a mode-400 directory (for example it runs as root).");
            }

            var report = RemoteInventoryReport.Scan([repository.Path]);
            var item = report.Repositories.Single();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(item.Path, Is.EqualTo(repository.Path));
                Assert.That(item.Error, Is.Not.Empty);
            }
        }
        finally
        {
            File.SetUnixFileMode(gitPath, originalMode);
        }
    }

    [Test]
    public void Scan_DoesNotChangeGitFilesOrContactRemote()
    {
        using var repository = GitScenarioRepo.Create();
        repository.Git("remote", "add", "origin", "https://forge.invalid/team/project.git");
        var before = SnapshotGitFiles(repository.Path);

        var report = RemoteInventoryReport.Scan([repository.Path]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Repositories, Has.Count.EqualTo(1));
            Assert.That(SnapshotGitFiles(repository.Path), Is.EqualTo(before));
        }
    }

    static Dictionary<string, (long Length, DateTime WriteTime)> SnapshotGitFiles(string path) =>
        Directory.EnumerateFiles(Path.Combine(path, ".git"), "*", SearchOption.AllDirectories)
            .ToDictionary(file => file, file =>
            {
                var info = new FileInfo(file);
                return (info.Length, info.LastWriteTimeUtc);
            }, StringComparer.Ordinal);
}

using GitWizard;
using LibGit2Sharp;

namespace GitWizardTests.TestSupport;

[TestFixture, NonParallelizable]
sealed class TempRepoFixtureEnvironmentTests
{
    static readonly string[] OverrideNames =
    [
        "GIT_CONFIG_COUNT",
        "GIT_CONFIG_KEY_0",
        "GIT_CONFIG_VALUE_0",
        "GIT_CONFIG_PARAMETERS",
        "PATH",
    ];

    readonly Dictionary<string, string?> _savedValues = [];

    [SetUp]
    public void SaveEnvironment()
    {
        foreach (var name in OverrideNames)
        {
            _savedValues[name] = Environment.GetEnvironmentVariable(name);
        }
    }

    [TearDown]
    public void RestoreEnvironment()
    {
        foreach (var (name, value) in _savedValues)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Test]
    public void AddOriginRemoteAndPush_IgnoresInheritedGitConfigOverrides()
    {
        Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", "1");
        Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", "remote.origin.pushurl");
        Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", "https://127.0.0.1:1/unreachable.git");

        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();

        string originUrl;
        string branch;
        using (var repository = new Repository(fixture.Path))
        {
            originUrl = repository.Network.Remotes["origin"].Url;
            branch = repository.Head.FriendlyName;
        }

        using var origin = new Repository(originUrl);
        Assert.That(origin.Branches[branch], Is.Not.Null, "push must reach the local bare origin");
    }

    [Test]
    public void ConvertedBuilders_DoNotRequireGitOnPath_Issue851()
    {
        using var emptyPath = new TempDirectory();
        Environment.SetEnvironmentVariable("PATH", emptyPath.Path);

        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();
        fixture.AddTagAndPush("lightweight");
        fixture.AddAnnotatedTagAndPush("annotated", "message");
        fixture.AdvanceOriginIndependently("remote.txt");
        var worktreePath = fixture.AddWorktree("linked");

        Assert.That(Directory.Exists(worktreePath), Is.True);
    }

    [Test]
    public void Copy_ProducesIndependentRepositoryWithoutGitOnPath()
    {
        using var emptyPath = new TempDirectory();
        Environment.SetEnvironmentVariable("PATH", emptyPath.Path);

        var template = TempRepoFixture.CreateWithInitialCommit();
        try
        {
            using var first = template.Copy();
            using var second = template.Copy();

            first.AddUntrackedFile("copy-only.txt");
            first.AppendCommit("copy-commit.txt");

            var firstRepo = new GitWizardRepository(first.Path);
            var secondRepo = new GitWizardRepository(second.Path);
            var templateRepo = new GitWizardRepository(template.Path);
            firstRepo.Refresh();
            secondRepo.Refresh();
            templateRepo.Refresh();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstRepo.HasPendingChanges, Is.True);
                Assert.That(secondRepo.HasPendingChanges, Is.False);
                Assert.That(templateRepo.HasPendingChanges, Is.False);
                Assert.That(File.Exists(Path.Combine(second.Path, "copy-only.txt")), Is.False);
                Assert.That(File.Exists(Path.Combine(second.Path, "copy-commit.txt")), Is.False);
                Assert.That(File.Exists(Path.Combine(template.Path, "copy-only.txt")), Is.False);
                Assert.That(File.Exists(Path.Combine(template.Path, "copy-commit.txt")), Is.False);
            }
        }
        finally
        {
            template.Dispose();
        }

        Assert.Throws<ObjectDisposedException>(() => template.Copy());
    }

    [Test, Category("Slow")]
    public void Copy_SubmoduleTemplate_PreservesSubmoduleLayoutWithoutGitOnPath()
    {
        using var template = TempRepoFixture.CreateWithInitialCommit();
        template.AddInitializedSubmodule("ext/lib");

        using var emptyPath = new TempDirectory();
        Environment.SetEnvironmentVariable("PATH", emptyPath.Path);

        using var first = template.Copy();
        using var second = template.Copy();

        var firstRepo = new GitWizardRepository(first.Path);
        var secondRepo = new GitWizardRepository(second.Path);
        var templateRepo = new GitWizardRepository(template.Path);
        firstRepo.Refresh();
        secondRepo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstRepo.RefreshError, Is.Null);
            Assert.That(firstRepo.HasPendingChanges, Is.False);
            Assert.That(firstRepo.HasSubmoduleIssues, Is.False);
            Assert.That(firstRepo.Submodules, Has.Count.EqualTo(1));
            Assert.That(secondRepo.RefreshError, Is.Null);
            Assert.That(secondRepo.HasPendingChanges, Is.False);
            Assert.That(secondRepo.HasSubmoduleIssues, Is.False);
            Assert.That(secondRepo.Submodules, Has.Count.EqualTo(1));
        }

        var untrackedFile = Path.Combine(first.Path, "ext/lib", "untracked.txt");
        File.WriteAllText(untrackedFile, "dirty");
        firstRepo.Refresh();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstRepo.RefreshError, Is.Null);
            Assert.That(firstRepo.HasPendingChanges, Is.True);
            Assert.That(firstRepo.NumberOfPendingChanges, Is.EqualTo(1));
        }

        File.Delete(untrackedFile);
        first.AdvanceSubmoduleCommit("ext/lib");

        firstRepo.Refresh();
        secondRepo.Refresh();
        templateRepo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstRepo.RefreshError, Is.Null);
            Assert.That(firstRepo.HasPendingChanges, Is.True);
            Assert.That(firstRepo.NumberOfPendingChanges, Is.EqualTo(1));
            Assert.That(File.Exists(Path.Combine(first.Path, "ext/lib", "drift.txt")), Is.True);
            Assert.That(secondRepo.RefreshError, Is.Null);
            Assert.That(secondRepo.HasPendingChanges, Is.False);
            Assert.That(templateRepo.RefreshError, Is.Null);
            Assert.That(templateRepo.HasPendingChanges, Is.False);
            Assert.That(File.Exists(Path.Combine(second.Path, "ext/lib", "untracked.txt")), Is.False);
            Assert.That(File.Exists(Path.Combine(second.Path, "ext/lib", "drift.txt")), Is.False);
            Assert.That(File.Exists(Path.Combine(template.Path, "ext/lib", "untracked.txt")), Is.False);
            Assert.That(File.Exists(Path.Combine(template.Path, "ext/lib", "drift.txt")), Is.False);
        }
    }
}

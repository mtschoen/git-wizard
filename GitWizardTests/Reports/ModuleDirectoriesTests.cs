using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

[TestFixture]
[NonParallelizable]
public class ModuleDirectoriesTests
{
    [Test]
    public void Expand_IncludesSubmoduleCheckoutAndOrphanModuleDirectory()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        var submodule = repository.AddInitializedSubmodule("external/sub");
        var module = Path.Combine(repository.Path, ".git", "modules", "external", "sub");

        var expanded = ModuleDirectories.Expand([repository.Path, submodule]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(expanded, Does.Contain(module));
            Assert.That(expanded.Count(path => path == module), Is.EqualTo(1));
        }
    }

    [Test]
    public void Expand_RecursesNestedModulesAndIgnoresNonRepositories()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        repository.AddInitializedSubmodule("external/sub");
        var nested = Path.Combine(repository.Path, ".git", "modules", "external", "sub", "modules", "nested");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "HEAD"), "ref: refs/heads/main\n");
        Directory.CreateDirectory(Path.Combine(nested, "objects"));
        Directory.CreateDirectory(Path.Combine(nested, "not-a-repository"));

        var expanded = ModuleDirectories.Expand([repository.Path]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(expanded, Does.Contain(nested));
            Assert.That(expanded.Any(path => path.EndsWith("not-a-repository", StringComparison.Ordinal)), Is.False);
        }
    }

    [Test]
    public void Expand_UnreadableModulesDirectory_KeepsTheRepositoryPath()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        var modules = Path.Combine(repository.Path, ".git", "modules");
        Directory.CreateDirectory(modules);
        using var denied = DeniedDirectory.Deny(modules);
        var previousSilent = GitWizardLog.SilentMode;
        var previousTyped = GitWizardLog.TypedLogMethod;
        var diagnostics = new List<string?>();
        GitWizardLog.SilentMode = true;
        GitWizardLog.TypedLogMethod = (message, _) => diagnostics.Add(message);
        try
        {
            var expanded = ModuleDirectories.Expand([repository.Path]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(expanded, Is.EqualTo([repository.Path]));
                Assert.That(diagnostics, Has.Some.Contains("Exception enumerating module directories"));
            }
        }
        finally
        {
            GitWizardLog.SilentMode = previousSilent;
            GitWizardLog.TypedLogMethod = previousTyped;
        }
    }

    [Test]
    public void Expand_IncludesModulesBeneathLinkedWorktreeCommonDirectory()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        repository.AddInitializedSubmodule("external/sub");
        var worktree = repository.AddWorktree("linked");
        var module = Path.Combine(repository.Path, ".git", "modules", "external", "sub");

        var expanded = ModuleDirectories.Expand([worktree]);

        Assert.That(expanded, Does.Contain(module));
    }
}

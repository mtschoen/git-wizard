using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

[TestFixture]
[NonParallelizable]
public class InventoryWalkTests
{
    TempDirectory? _tempDirectory;
    string? _tempRoot;
    bool _originalSilentMode;
    Action<string?> _originalLogMethod = Console.WriteLine;
    Action<string?, GitWizardLog.LogType>? _originalTypedLogMethod;

    [SetUp]
    public void SetUp()
    {
        _originalSilentMode = GitWizardLog.SilentMode;
        _originalLogMethod = GitWizardLog.LogMethod;
        _originalTypedLogMethod = GitWizardLog.TypedLogMethod;
        _tempDirectory = new TempDirectory("gw-inventory-");
        _tempRoot = _tempDirectory.Path;
        TestUtilities.ResetStaticCaches();
    }

    [TearDown]
    public void TearDown()
    {
        GitWizardLog.SilentMode = _originalSilentMode;
        GitWizardLog.LogMethod = _originalLogMethod;
        GitWizardLog.TypedLogMethod = _originalTypedLogMethod;
        _tempDirectory?.Dispose();
    }

    [Category("Slow")]
    [TestCase(false)]
    [TestCase(true, TestName = "ExpandAllClonePaths_IncludesSplitIndexSubmoduleCheckout_Issue1178")]
    public void ExpandAllClonePaths_IncludesRootRepoAndSubmoduleCheckout(bool splitIndex)
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        var submoduleDir = repo.AddInitializedSubmodule("external/sub");
        if (splitIndex)
        {
            TempRepoFixture.RunGit(repo.Path, "update-index", "--split-index");
        }

        var expanded = RepositoryInventory.ExpandAllClonePaths([repo.Path]);

        var normalizedRepo = SearchPaths.ResolveOnDiskPath(repo.Path);
        var normalizedSub = SearchPaths.ResolveOnDiskPath(submoduleDir);

        Assert.That(expanded, Does.Contain(normalizedRepo));
        Assert.That(expanded, Does.Contain(normalizedSub));
    }

    [Test]
    public void ExpandAllClonePaths_IncludesLinkedWorktree()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        var worktreeDir = repo.AddWorktree("feature-worktree");

        var expanded = RepositoryInventory.ExpandAllClonePaths([repo.Path]);

        var normalizedRepo = SearchPaths.ResolveOnDiskPath(repo.Path);
        var normalizedWt = SearchPaths.ResolveOnDiskPath(worktreeDir);

        Assert.That(expanded, Does.Contain(normalizedRepo));
        Assert.That(expanded, Does.Contain(normalizedWt));
    }

    [Test]
    [Category("Slow")]
    public void ExpandAllClonePaths_ListsCaseVariantSubmoduleOnce_Issue1184()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        const string indexedPath = "external/dep";
        const string declaredPath = "External/Dep";
        var child = fixture.AddInitializedSubmodule(indexedPath);
        TempRepoFixture.RunGit(fixture.Path, "config", "core.ignorecase", "true");
        TempRepoFixture.RunGit(fixture.Path, "config", "-f", ".gitmodules",
            $"submodule.{indexedPath}.path", declaredPath);

        var alias = Path.Combine(fixture.Path, declaredPath);
        if (!Directory.Exists(alias))
        {
            // On case-sensitive volumes both spellings need a marker for the same checkout.
            using var repository = new Repository(child);
            Directory.CreateDirectory(alias);
            File.WriteAllText(Path.Combine(alias, ".git"), $"gitdir: {repository.Info.Path}\n");
        }
        TempRepoFixture.RunGit(fixture.Path, "update-index", "--split-index");

        var expanded = RepositoryInventory.ExpandAllClonePaths([fixture.Path]);

        Assert.That(expanded, Is.EquivalentTo([
            SearchPaths.ResolveOnDiskPath(fixture.Path), SearchPaths.ResolveOnDiskPath(child)
        ]));
    }

    [Category("Slow")]
    [Test]
    public void ExpandAllClonePaths_DeduplicatesOverlappingPaths()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        var submoduleDir = repo.AddInitializedSubmodule("external/sub");

        // Pass both the parent repo and the submodule directly
        var expanded = RepositoryInventory.ExpandAllClonePaths([repo.Path, submoduleDir, repo.Path]);

        var normalizedRepo = SearchPaths.ResolveOnDiskPath(repo.Path);
        var normalizedSub = SearchPaths.ResolveOnDiskPath(submoduleDir);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(expanded.Count(p => string.Equals(p, normalizedRepo, StringComparison.OrdinalIgnoreCase)), Is.EqualTo(1));
            Assert.That(expanded.Count(p => string.Equals(p, normalizedSub, StringComparison.OrdinalIgnoreCase)), Is.EqualTo(1));
        }
    }

    [Test]
    public void ExpandAllClonePaths_IgnoresInvalidPaths()
    {
        var nonexistent = Path.Combine(_tempRoot!, "nonexistent");
        var expanded = RepositoryInventory.ExpandAllClonePaths([nonexistent]);

        Assert.That(expanded, Is.Empty);
    }

    [Test]
    public void ExpandAllClonePaths_IgnoresExistingNonRepoDirectories()
    {
        var plainDir = Path.Combine(_tempRoot!, "plain-folder");
        Directory.CreateDirectory(plainDir);
        File.WriteAllText(Path.Combine(plainDir, "test.txt"), "hello");

        var expanded = RepositoryInventory.ExpandAllClonePaths([plainDir]);

        Assert.That(expanded, Is.Empty);
    }

    [Test]
    public void ExpandAllClonePaths_MixedValidAndInvalidDirectories_ReturnsOnlyValidClones()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        var plainDir = Path.Combine(_tempRoot!, "plain-folder");
        Directory.CreateDirectory(plainDir);
        var unsupportedRepoPath = Path.Combine(_tempRoot!, "reftable-repo");
        Directory.CreateDirectory(unsupportedRepoPath);
        Repository.Init(unsupportedRepoPath);
        File.AppendAllText(
            Path.Combine(unsupportedRepoPath, ".git", "config"),
            "\n[core]\n\trepositoryformatversion = 1\n[extensions]\n\trefstorage = reftable\n");
        var nonexistent = Path.Combine(_tempRoot!, "does-not-exist");

        var outputs = new List<string?>();
        GitWizardLog.SilentMode = false;
        GitWizardLog.TypedLogMethod = null;
        GitWizardLog.LogMethod = outputs.Add;

        var expanded = RepositoryInventory.ExpandAllClonePaths([plainDir, unsupportedRepoPath, repo.Path, nonexistent]);

        var normalizedRepo = SearchPaths.ResolveOnDiskPath(repo.Path);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(expanded, Is.EqualTo([normalizedRepo]));
            Assert.That(outputs, Has.Some.Contains($"Exception opening repository at {unsupportedRepoPath}"));
        }
    }

    [Test]
    public async Task DiscoverAllCloneInventoryAsync_FindsClonesUnderAConfiguredSearchPath()
    {
        var cloneRoot = Path.Combine(_tempRoot!, "clone_root");
        Directory.CreateDirectory(cloneRoot);

        var firstClonePath = Path.Combine(cloneRoot, "test_repo");
        Directory.CreateDirectory(firstClonePath);
        Repository.Init(firstClonePath);
        using (var repo = new Repository(firstClonePath))
        {
            var readme = Path.Combine(firstClonePath, "README.md");
            await File.WriteAllTextAsync(readme, "first clone").ConfigureAwait(false);
            Commands.Stage(repo, "README.md");
            var sig = new Signature("Test", "test@example.com", FixedTime.Offset);
            repo.Commit("initial", sig, sig);
        }

        // Also create a bare-ish clone in cloneRoot
        var bareRepoPath = Path.Combine(cloneRoot, "bare_repo.git");
        Directory.CreateDirectory(bareRepoPath);
        Repository.Init(bareRepoPath, isBare: true);

        var config = new GitWizardConfiguration { SearchPaths = { cloneRoot } };
        var coordinator = new RepositoryDiscoveryCoordinator(RepositoryDiscoveryDependencies.CreateDefault());
        await using var inventory = await RepositoryInventory.DiscoverAllCloneInventoryAsync(config, null, true, coordinator);
        var allClones = inventory.Inventory.Paths;

        var normalizedFirstClone = SearchPaths.ResolveOnDiskPath(firstClonePath);
        var normalizedBareRepo = SearchPaths.ResolveOnDiskPath(bareRepoPath);

        Assert.That(allClones, Does.Contain(normalizedFirstClone));
        Assert.That(allClones, Does.Contain(normalizedBareRepo));
    }

    [Test]
    public async Task DiscoverAllCloneInventoryAsync_BareRepoInIgnoredPath_IsExcluded()
    {
        var scanDir = Path.Combine(_tempRoot!, "scan_root");
        Directory.CreateDirectory(scanDir);

        var ignoredDir = Path.Combine(scanDir, "ignored_folder");
        Directory.CreateDirectory(ignoredDir);

        var bareRepoPath = Path.Combine(ignoredDir, "bare_repo.git");
        Directory.CreateDirectory(bareRepoPath);
        Repository.Init(bareRepoPath, isBare: true);

        var config = new GitWizardConfiguration
        {
            SearchPaths = { scanDir },
            IgnoredPaths = { ignoredDir }
        };

        var coordinator = new RepositoryDiscoveryCoordinator(RepositoryDiscoveryDependencies.CreateDefault());
        await using var inventory = await RepositoryInventory.DiscoverAllCloneInventoryAsync(config, null, true, coordinator);
        var allClones = inventory.Inventory.Paths;
        var normalizedBareRepo = SearchPaths.ResolveOnDiskPath(bareRepoPath);

        Assert.That(allClones, Does.Not.Contain(normalizedBareRepo));
    }

    [Test]
    public void ExpandAllClonePaths_WorktreeWhoseDirectoryWasDeleted_IsSkippedAndTheRepositoryKept()
    {
        GitWizardLog.SilentMode = true;
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        var worktreeDir = repo.AddWorktree("feature-worktree");
        Directory.Delete(worktreeDir, recursive: true);

        var expanded = RepositoryInventory.ExpandAllClonePaths([repo.Path]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(expanded, Does.Contain(SearchPaths.ResolveOnDiskPath(repo.Path)));
            Assert.That(expanded, Does.Not.Contain(SearchPaths.ResolveOnDiskPath(worktreeDir)));
        }
    }

    [Category("Slow")]
    [Test]
    public void ExpandAllClonePaths_UninitializedSubmodule_IsNotACloneYet()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        repo.AddUninitializedSubmodule("external/pending");

        var expanded = RepositoryInventory.ExpandAllClonePaths([repo.Path]);

        Assert.That(expanded, Is.EqualTo([SearchPaths.ResolveOnDiskPath(repo.Path)]));
    }

    [Test]
    public void ExpandAllClonePaths_BareRepositoryWithLinkedWorktree_KeepsBothWithoutSubmoduleException()
    {
        using var source = TempRepoFixture.CreateWithInitialCommit();
        TempRepoFixture.RunGit(source.Path, "branch", "linked-branch");
        var bareRepoPath = Path.Combine(_tempRoot!, "bare.git");
        var worktreePath = Path.Combine(_tempRoot!, "wt");
        TempRepoFixture.RunGit(_tempRoot!, "clone", "--bare", source.Path, bareRepoPath);
        TempRepoFixture.RunGit(bareRepoPath, "worktree", "add", worktreePath, "linked-branch");

        var outputs = new List<string?>();
        GitWizardLog.SilentMode = false;
        GitWizardLog.TypedLogMethod = null;
        GitWizardLog.LogMethod = outputs.Add;

        var expanded = RepositoryInventory.ExpandAllClonePaths([bareRepoPath]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(expanded, Does.Contain(SearchPaths.ResolveOnDiskPath(bareRepoPath)));
            Assert.That(expanded, Does.Contain(SearchPaths.ResolveOnDiskPath(worktreePath)));
            Assert.That(outputs, Is.Empty);
        }
    }

    [Test]
    public void LogRepositoryOpenException_OwnershipBlocked_LogsSingleLineWarningWithoutStackTrace()
    {
        var repositoryPath = Path.Combine(_tempRoot!, "unowned-repo");
        Exception thrown;
        try
        {
            throw new LibGit2SharpException($"repository path '{repositoryPath}' is not owned by current user");
        }
        catch (LibGit2SharpException exception)
        {
            thrown = exception;
        }

        var outputs = new List<string?>();
        GitWizardLog.SilentMode = false;
        GitWizardLog.TypedLogMethod = null;
        GitWizardLog.LogMethod = outputs.Add;

        GitWizardRepository.LogRepositoryOpenException(repositoryPath, thrown);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outputs, Has.Count.EqualTo(1));
            Assert.That(outputs[0], Does.Contain($"Warning: {GitWizardRepository.OwnershipBlockedError}: {repositoryPath}"));
            Assert.That(outputs[0], Does.Not.Contain("Exception follows:"));
            Assert.That(outputs[0], Does.Not.Contain(nameof(LogRepositoryOpenException_OwnershipBlocked_LogsSingleLineWarningWithoutStackTrace)));
        }
    }
}

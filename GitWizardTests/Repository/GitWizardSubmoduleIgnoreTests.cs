using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>
/// The default scan reports a parent the way <c>git status</c> does when a submodule is covered by
/// <c>submodule.&lt;name&gt;.ignore</c> (repository configuration, then <c>.gitmodules</c>) or by
/// <c>diff.ignoreSubmodules</c>. Each row's expectation is what Git prints for the same fixture.
/// </summary>
[Category("Slow")]
public class GitWizardSubmoduleIgnoreTests
{
    const string SubmodulePath = "ext/lib";
    TempRepoFixture? _submoduleTemplate;

    public enum ChildChange
    {
        None = 0,
        TrackedEdit = 1,
        UntrackedFile = 2,
        OtherCommit = 3,
        TrackedEditAndUntrackedFile = 4,
        OtherCommitAndTrackedEdit = 5,
    }

    [OneTimeTearDown]
    public void DisposeSubmoduleTemplate()
    {
        _submoduleTemplate?.Dispose();
        _submoduleTemplate = null;
    }

    [TestCase(null, null, null, ChildChange.None, false, TestName = "NoIgnoreCleanChild_IsClean")]
    [TestCase(null, null, null, ChildChange.TrackedEdit, true, TestName = "NoIgnoreEditedChild_IsDirty")]
    [TestCase("dirty", null, null, ChildChange.TrackedEdit, false, TestName = "GitmodulesDirtyEditedChild_IsClean")]
    [TestCase("all", null, null, ChildChange.OtherCommit, false, TestName = "GitmodulesAllOtherCommit_IsClean")]
    [TestCase("untracked", null, null, ChildChange.UntrackedFile, false, TestName = "GitmodulesUntrackedUntrackedFile_IsClean")]
    [TestCase("none", "all", null, ChildChange.TrackedEdit, false, TestName = "RepositoryAllOverridesGitmodulesNone_IsClean")]
    [TestCase("all", "none", null, ChildChange.TrackedEdit, true, TestName = "RepositoryNoneOverridesGitmodulesAll_IsDirty")]
    [TestCase(null, null, "all", ChildChange.TrackedEdit, false, TestName = "DiffIgnoreAllEditedChild_IsClean")]
    [TestCase(null, null, "all", ChildChange.OtherCommit, false, TestName = "DiffIgnoreAllOtherCommit_IsClean")]
    [TestCase("none", null, "all", ChildChange.TrackedEdit, true, TestName = "GitmodulesNoneOverridesDiffIgnoreAll_IsDirty")]
    [TestCase("dirty", null, null, ChildChange.OtherCommit, true, TestName = "GitmodulesDirtyOtherCommit_IsDirty")]
    [TestCase("untracked", null, null, ChildChange.TrackedEdit, true, TestName = "GitmodulesUntrackedTrackedEdit_IsDirty")]
    [TestCase("untracked", null, null, ChildChange.TrackedEditAndUntrackedFile, true,
        TestName = "GitmodulesUntrackedTrackedEditAndUntrackedFile_IsDirty")]
    [TestCase("untracked", null, null, ChildChange.OtherCommit, true, TestName = "GitmodulesUntrackedOtherCommit_IsDirty")]
    [TestCase("dirty", null, null, ChildChange.OtherCommitAndTrackedEdit, true,
        TestName = "GitmodulesDirtyOtherCommitAndTrackedEdit_IsDirty")]
    public void Refresh_SubmoduleIgnoreSettings_MatchGitStatus(string? gitmodulesIgnore,
        string? repositoryIgnore, string? diffIgnore, ChildChange change, bool expectedDirty)
    {
        using var fixture = CopySubmoduleFixture(out var submoduleDirectory);
        Configure(fixture.Path, gitmodulesIgnore, repositoryIgnore, diffIgnore);
        Apply(fixture, submoduleDirectory, change);

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.RefreshError, Is.Null);
            Assert.That(repo.HasPendingChanges, Is.EqualTo(expectedDirty));
            Assert.That(repo.NumberOfPendingChanges, Is.EqualTo(expectedDirty ? 1 : 0));
        }
    }

    [TestCase(null, null, true, TestName = "LinkedWorktree_NoIgnore_PreservesRemotesAndTracking")]
    [TestCase("dirty", null, false, TestName = "LinkedWorktree_RepositoryDirtyIgnore_IsCleanAndPreservesRemotes")]
    [TestCase(null, "all", false, TestName = "LinkedWorktree_DiffIgnoreAll_IsCleanAndPreservesRemotes")]
    public void Refresh_LinkedWorktreeWithDirtySubmodule_HonoursSharedConfigAndPreservesRemotes(
        string? repositoryIgnore, string? diffIgnore, bool expectedDirty)
    {
        using var fixture = CopySubmoduleFixture(out _);
        using (var parent = new Repository(fixture.Path))
        {
            var wtBranch = parent.Branches.Add("wt-branch", parent.Head.Tip);
            Commands.Checkout(parent, wtBranch);
        }

        fixture.AddOriginRemoteAndPush();
        using (var parent = new Repository(fixture.Path))
        {
            Commands.Checkout(parent, parent.Branches["master"] ?? parent.Branches["main"]);
        }

        Configure(fixture.Path, gitmodulesIgnore: null, repositoryIgnore, diffIgnore);

        using var worktree = new TempDirectory("gw-wt-sm-", create: false);
        TempRepoFixture.RunGit(fixture.Path, "worktree", "add", worktree.Path, "wt-branch");
        TempRepoFixture.RunGit(worktree.Path, "-c", "protocol.file.allow=always", "submodule", "update", "--init");
        Apply(fixture, Path.Combine(worktree.Path, SubmodulePath), ChildChange.TrackedEdit);

        var worktreeRepo = new GitWizardRepository(worktree.Path) { IsWorktree = true };
        worktreeRepo.Refresh(allBranches: true);

        var branch = worktreeRepo.Branches?.FirstOrDefault(b => b.Name == "wt-branch");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(worktreeRepo.RefreshError, Is.Null);
            Assert.That(worktreeRepo.HasPendingChanges, Is.EqualTo(expectedDirty));
            Assert.That(worktreeRepo.NumberOfPendingChanges, Is.EqualTo(expectedDirty ? 1 : 0));
            Assert.That(worktreeRepo.RemoteUrls, Is.Not.Empty,
                "Resolving submodule ignore settings must not drop the linked worktree's shared config or remotes.");
            Assert.That(branch?.HasUpstream, Is.True,
                "Resolving submodule ignore settings must preserve branch upstream tracking on a linked worktree.");
        }
    }

    TempRepoFixture CopySubmoduleFixture(out string submoduleDirectory)
    {
        if (_submoduleTemplate is null)
        {
            var template = TempRepoFixture.CreateWithInitialCommit();
            try
            {
                template.AddInitializedSubmodule(SubmodulePath);
            }
            catch
            {
                template.Dispose();
                throw;
            }

            _submoduleTemplate = template;
        }

        var copy = _submoduleTemplate.Copy();
        submoduleDirectory = Path.Combine(copy.Path, SubmodulePath);
        return copy;
    }

    static void Configure(string parentDirectory, string? gitmodulesIgnore, string? repositoryIgnore,
        string? diffIgnore)
    {
        var key = $"submodule.{SubmodulePath}.ignore";
        if (gitmodulesIgnore != null)
        {
            TempRepoFixture.RunGit(parentDirectory, "config", "-f", ".gitmodules", key, gitmodulesIgnore);
            using var parent = new Repository(parentDirectory);
            Commands.Stage(parent, ".gitmodules");
            var author = parent.Head.Tip.Author;
            parent.Commit("declare submodule ignore", author, author);
        }

        if (repositoryIgnore != null)
        {
            TempRepoFixture.RunGit(parentDirectory, "config", key, repositoryIgnore);
        }

        if (diffIgnore != null)
        {
            TempRepoFixture.RunGit(parentDirectory, "config", "diff.ignoreSubmodules", diffIgnore);
        }
    }

    static void Apply(TempRepoFixture fixture, string submoduleDirectory, ChildChange change)
    {
        if (change is ChildChange.OtherCommit or ChildChange.OtherCommitAndTrackedEdit)
        {
            fixture.AdvanceSubmoduleCommit(SubmodulePath);
        }

        if (change is ChildChange.TrackedEdit or ChildChange.TrackedEditAndUntrackedFile
            or ChildChange.OtherCommitAndTrackedEdit)
        {
            File.AppendAllText(Path.Combine(submoduleDirectory, "lib.txt"), "edited");
        }

        if (change is ChildChange.UntrackedFile or ChildChange.TrackedEditAndUntrackedFile)
        {
            File.WriteAllText(Path.Combine(submoduleDirectory, "untracked.txt"), "untracked");
        }
    }
}

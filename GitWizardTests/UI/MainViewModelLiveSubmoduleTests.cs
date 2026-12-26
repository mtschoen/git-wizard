using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;

namespace GitWizardTests.UI;

// Covers LiveWatchViewModel.Superprojects.cs: a Changed event credited to a nested root.
[NonParallelizable]
public class MainViewModelLiveSubmoduleTests : MainViewModelLiveEventFixture
{
    [Test]
    public async Task ApplyLiveEvent_Changed_InSubmodule_MarksSuperprojectDirty_Issue1289()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var submodulePath = fixture.AddInitializedSubmodule("library");
        var parent = new GitWizardRepository(fixture.Path);
        parent.Refresh();
        var submodule = new GitWizardRepository(submodulePath);
        submodule.Refresh();
        await using var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(parent, streaming: false);
        viewModel.RepositoryList.AddRepository(submodule, streaming: false);
        Assert.That(parent.HasPendingChanges, Is.False);

        await File.WriteAllTextAsync(Path.Combine(submodulePath, "untracked.txt"), "pending");
        await viewModel.LiveWatch.ApplyLiveEventAsync(
            new RepositoryChangeEvent(submodulePath, RepositoryChangeKind.Changed));

        var parentNode = viewModel.RepositoryList.RepositoryMap[fixture.Path];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(submodule.HasPendingChanges, Is.True);
            Assert.That(parentNode.Repository.HasPendingChanges, Is.True);
            Assert.That(parentNode.DisplayText, Does.Contain("*"));
        }
    }

    [Test]
    public async Task ApplyLiveEvent_Changed_InNestedNonSubmodule_LeavesEnclosingRepositoryAlone_Issue1289()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var nestedPath = Path.Combine(fixture.Path, "nested");
        LibGit2Sharp.Repository.Init(nestedPath);
        var enclosingRefreshes = 0;
        var enclosing = new GitWizardRepository(fixture.Path);
        enclosing.Refresh();
        enclosing.PhaseObserverForTesting = phase => enclosingRefreshes += phase == 0 ? 1 : 0;
        await using var viewModel = NewViewModel();
        viewModel.RepositoryList.AddRepository(enclosing, streaming: false);
        viewModel.RepositoryList.AddRepository(new GitWizardRepository(nestedPath), streaming: false);

        await viewModel.LiveWatch.ApplyLiveEventAsync(
            new RepositoryChangeEvent(nestedPath, RepositoryChangeKind.Changed));

        Assert.That(enclosingRefreshes, Is.Zero);
    }
}

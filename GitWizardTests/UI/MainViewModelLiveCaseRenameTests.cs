using GitWizard;
using GitWizard.Watch;
using GitWizardTests.TestSupport;

namespace GitWizardTests.UI;

// Covers LiveWatchViewModel.cs rename correlation for a directory renamed only in case. A case-insensitive
// file system still answers for the old spelling afterwards; elsewhere it is an ordinary rename.
[NonParallelizable]
public class MainViewModelLiveCaseRenameTests
{
    [Test]
    public async Task ApplyLiveEvent_CaseOnlyDirectoryRename_CorrelatesAsRename_Issue1236()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();
        var oldPath = fixture.Path;
        var newPath = Path.Combine(Path.GetDirectoryName(oldPath)!, Path.GetFileName(oldPath).ToUpperInvariant());
        var oldRepository = new GitWizardRepository(oldPath);
        oldRepository.Refresh();

        // The controlled clock never fires the expiry window: only correlation can remove the old row.
        await using var viewModel = TestViewModels.Create(timeProvider: new ControlledDelayClock());
        viewModel.LiveWatch.IsLive = true;
        viewModel.RepositoryList.AddRepository(oldRepository, streaming: false);

        var intermediatePath = oldPath + "-renaming";
        Directory.Move(oldPath, intermediatePath);
        Directory.Move(intermediatePath, newPath);
        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(oldPath, RepositoryChangeKind.Deleted));
        await viewModel.LiveWatch.ApplyLiveEventAsync(new RepositoryChangeEvent(newPath, RepositoryChangeKind.Created));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.RepositoryList.RepositoryMap.Keys, Is.EqualTo([newPath]));
            Assert.That(viewModel.RepositoryList.AllRepositories.Select(node => node.WorkingDirectory), Is.EqualTo([newPath]));
            Assert.That(viewModel.RepositoryList.Repositories.Select(node => node.WorkingDirectory), Is.EqualTo([newPath]));
        }
    }
}

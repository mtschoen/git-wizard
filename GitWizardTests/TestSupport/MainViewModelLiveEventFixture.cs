using GitWizard;
using GitWizardUI.ViewModels;

namespace GitWizardTests.TestSupport;

// View model and repository construction shared by the live event fixtures.
public abstract class MainViewModelLiveEventFixture
{
    private protected static MainViewModel NewViewModel(TimeProvider? timeProvider = null)
    {
        var viewModel = TestViewModels.Create(timeProvider: timeProvider);
        viewModel.LiveWatch.IsLive = true;
        return viewModel;
    }

    private protected static GitWizardRepository Repo(string workingDirectory, params string[] remotes)
    {
        var repository = new GitWizardRepository(workingDirectory);
        repository.RefreshRemoteUrls(remotes);
        return repository;
    }
}

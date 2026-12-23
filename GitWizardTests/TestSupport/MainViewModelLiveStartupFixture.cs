using GitWizard;
using GitWizardUI.ViewModels;

namespace GitWizardTests.TestSupport;

// View model and repository construction shared by the live startup fixtures.
public abstract class MainViewModelLiveStartupFixture
{
    private protected static MainViewModel NewViewModel()
        => TestViewModels.Create();

    private protected static GitWizardRepository Repo(string workingDirectory, params string[] remotes)
    {
        var repository = new GitWizardRepository(workingDirectory);
        repository.RefreshRemoteUrls(remotes);
        return repository;
    }
}

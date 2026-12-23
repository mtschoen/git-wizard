using GitWizard;
using GitWizardUI.ViewModels;

namespace GitWizardTests.TestSupport;

// View model and repository construction shared by the grouping, sort and search fixtures.
public abstract class MainViewModelGroupingFixture
{
    private protected static MainViewModel NewViewModel() => TestViewModels.Create();

    private protected static GitWizardRepository Repo(string workingDirectory, params string[] remotes)
    {
        var repository = new GitWizardRepository(workingDirectory);
        repository.RemoteUrls.AddRange(remotes);
        return repository;
    }
}

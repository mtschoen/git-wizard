using GitWizard;

namespace GitWizardTests.TestSupport;

// Log mode reset shared by the branch divergence cache fixtures.
public abstract class GitWizardRepositoryBranchDivergenceCacheFixture
{
    [TearDown]
    public void TearDown() => GitWizardLog.SilentMode = true;
}

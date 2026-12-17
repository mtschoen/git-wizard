using GitWizard;

namespace GitWizardTests;

/// <summary>
/// Checks the home that <see cref="GlobalTestSetup"/> gives the whole run, so this fixture must not use a
/// <see cref="GitWizardTests.TestSupport.LocalFilesSandbox"/> of its own.
/// </summary>
[TestFixture, NonParallelizable]
public class LocalFilesRunHomeTests
{
    [Test]
    public void GetLocalFilesPath_ReturnsNonEmpty()
    {
        var path = LocalFiles.GetLocalFilesPath();
        Assert.That(path, Is.Not.Null.And.Not.Empty);
    }

    [Test]
    public void GetLocalFilesPath_ContainsUserProfile()
    {
        if (GlobalTestSetup.UsesExplicitIsolation)
        {
            Assert.Ignore("An explicitly isolated run keeps its data directory under the supplied GITWIZARD_HOME, not the user profile.");
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var path = LocalFiles.GetLocalFilesPath();
        Assert.That(path, Does.Contain(profile));
    }

    [Test]
    public void GetLocalFilesPath_NeverResolvesToTheRealGitWizardDirectoryDuringTests()
    {
        var real = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".GitWizard");
        Assert.That(LocalFiles.GetLocalFilesPath(), Is.Not.EqualTo(real),
            "Tests must resolve local files to an isolated temp home - a real-dir TryDeleteAllLocalFiles wipes the user's config.");
    }
}

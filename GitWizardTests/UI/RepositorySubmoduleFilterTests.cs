using GitWizard;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;
using LibGit2Sharp;

namespace GitWizardTests;

[NonParallelizable]
[Category("Slow")]
public class RepositorySubmoduleFilterTests
{
    static Signature Author { get; } = new("Test", "test@example.com", FixedTime.Offset);

    [Test]
    public async Task Issue1047_CheckoutFilter_ShowsCleanSubmoduleAtWrongRef()
    {
        using var sandbox = new LocalFilesSandbox();
        using var superFixture = TempRepoFixture.CreateWithInitialCommit();
        var submoduleDirectory = superFixture.AddInitializedSubmodule("external/libfoo");

        string originalCommit;
        string branchName;
        using (var submodule = new Repository(submoduleDirectory))
        {
            originalCommit = submodule.Head.Tip!.Sha;
            branchName = submodule.Head.FriendlyName;
            var upstreamPath = submodule.Network.Remotes["origin"].Url.Replace('/', Path.DirectorySeparatorChar);
            await File.WriteAllTextAsync(Path.Combine(upstreamPath, "v2.txt"), "v2");
            using var upstream = new Repository(upstreamPath);
            Commands.Stage(upstream, "v2.txt");
            upstream.Commit("second upstream commit", Author, Author);
        }

        TempRepoFixture.RunGit(submoduleDirectory, "fetch", "origin");
        TempRepoFixture.RunGit(submoduleDirectory, "checkout", branchName);
        TempRepoFixture.RunGit(submoduleDirectory, "merge", "--ff-only", $"origin/{branchName}");
        TempRepoFixture.RunGit(superFixture.Path, "add", "external/libfoo");
        using (var superproject = new Repository(superFixture.Path))
        {
            superproject.Commit("pin submodule to second commit", Author, Author);
        }

        TempRepoFixture.RunGit(submoduleDirectory, "-c", "advice.detachedHead=false",
            "checkout", "--detach", originalCommit);
        await LocalFiles.SaveCachedRepositoryPathsAsync([superFixture.Path]);
        var viewModel = TestViewModels.Create();
        try
        {
            await viewModel.Refresh.RefreshAsync();
            var node = viewModel.RepositoryList.AllRepositories.Single();
            var child = node.Children.Single();

            viewModel.RepositoryList.ToggleFilter(FilterType.SubmoduleCheckout);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(node.Repository.SubmoduleHealth["external/libfoo"].Status,
                    Is.EqualTo(SubmoduleHealthStatus.WrongRef));
                Assert.That(child.Repository.HasPendingChanges, Is.False);
                Assert.That(child.Repository.LocalOnlyCommits, Is.False);
                Assert.That(viewModel.RepositoryList.Repositories, Does.Contain(node));
            }
        }
        finally
        {
            await viewModel.DisposeAsync();
        }
    }

    [Test]
    public async Task Issue1047_UninitializedFilter_ShowsUninitializedSubmodule()
    {
        using var sandbox = new LocalFilesSandbox();
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddUninitializedSubmodule("external/libfoo");
        await LocalFiles.SaveCachedRepositoryPathsAsync([fixture.Path]);
        var viewModel = TestViewModels.Create();
        try
        {
            await viewModel.Refresh.RefreshAsync();
            var node = viewModel.RepositoryList.AllRepositories.Single();

            viewModel.RepositoryList.ToggleFilter(FilterType.SubmoduleUninitialized);

            Assert.That(viewModel.RepositoryList.Repositories, Does.Contain(node));
        }
        finally
        {
            await viewModel.DisposeAsync();
        }
    }

    [Test]
    public async Task Issue1047_ConfigFilter_UsesMissingFromIndexHealth()
    {
        using var sandbox = new LocalFilesSandbox();
        using var missingFixture = TempRepoFixture.CreateWithInitialCommit();
        missingFixture.AddOrphanedGitmodulesEntry("libfoo", "external/libfoo");
        using var uninitializedFixture = TempRepoFixture.CreateWithInitialCommit();
        uninitializedFixture.AddUninitializedSubmodule("external/libfoo");
        await LocalFiles.SaveCachedRepositoryPathsAsync([missingFixture.Path, uninitializedFixture.Path]);
        var viewModel = TestViewModels.Create();
        try
        {
            await viewModel.Refresh.RefreshAsync();
            var missingNode = viewModel.RepositoryList.AllRepositories.Single(
                node => node.WorkingDirectory == missingFixture.Path);
            var uninitializedNode = viewModel.RepositoryList.AllRepositories.Single(
                node => node.WorkingDirectory == uninitializedFixture.Path);

            viewModel.RepositoryList.ToggleFilter(FilterType.SubmoduleConfigIssue);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(viewModel.RepositoryList.Repositories, Does.Contain(missingNode));
                Assert.That(viewModel.RepositoryList.Repositories, Does.Not.Contain(uninitializedNode));
            }
        }
        finally
        {
            await viewModel.DisposeAsync();
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Issue1070_ConfigFilter_ShowsUndeclaredGitlink(bool hasGitmodules)
    {
        using var sandbox = new LocalFilesSandbox();
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddGitlinkWithoutGitmodules("orphan/lib");
        if (hasGitmodules)
        {
            fixture.AddOrphanedGitmodulesEntry("other", "other/lib");
        }

        await LocalFiles.SaveCachedRepositoryPathsAsync([fixture.Path]);
        var viewModel = TestViewModels.Create();
        try
        {
            await viewModel.Refresh.RefreshAsync();
            var node = viewModel.RepositoryList.AllRepositories.Single();

            viewModel.RepositoryList.ToggleFilter(FilterType.SubmoduleConfigIssue);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(node.Repository.SubmoduleHealth["orphan/lib"].Status,
                    Is.EqualTo(SubmoduleHealthStatus.MissingFromGitmodules));
                Assert.That(viewModel.RepositoryList.Repositories, Does.Contain(node));
            }
        }
        finally
        {
            await viewModel.DisposeAsync();
        }
    }

    [Test]
    public async Task Issue1047_CheckoutFilter_ShowsCachedRowWithWrongRefHealth()
    {
        using var sandbox = new LocalFilesSandbox();
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddSubmoduleAtWrongRef("external/libfoo");
        var configuration = await GitWizardConfiguration.GetGlobalConfigurationAsync();
        await LocalFiles.SaveCachedRepositoryPathsAsync([fixture.Path]);
        await using var freshReport = await GitWizardReport.GenerateReportAsync(
            configuration,
            [fixture.Path],
            updateHandler: null,
            new GitWizardReportOptions { NoMft = true });
        await freshReport.SaveAsync(GitWizardReport.GetCachedReportPath());
        TestUtilities.ResetStaticCaches();
        var cachedPaths = await LocalFiles.GetCachedRepositoryPathsAsync();
        var cachedReport = await GitWizardReport.GetCachedReportAsync();
        var viewModel = TestViewModels.Create();
        try
        {
            viewModel.RepositoryList.PrePopulateFromReport(cachedPaths, cachedReport);
            var node = viewModel.RepositoryList.AllRepositories.Single();

            viewModel.RepositoryList.ToggleFilter(FilterType.SubmoduleCheckout);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(node.Repository.SubmoduleHealth["external/libfoo"].Status,
                    Is.EqualTo(SubmoduleHealthStatus.WrongRef));
                Assert.That(node.Children, Is.Empty);
                Assert.That(viewModel.RepositoryList.Repositories, Does.Contain(node));
            }
        }
        finally
        {
            await viewModel.DisposeAsync();
        }
    }
}

using GitWizard;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;

namespace GitWizardTests;

// Refresh tests are split by concern because the combined fixture exceeds 500 lines.
// Covers RepositoryListViewModel.Rows.cs (UpdateCompletedRepository), RepositoryListViewModel.Groups.cs, and RepositoryListViewModel.cs.
[NonParallelizable]
public class MainViewModelUpdateCompletedRepositoryTests
{
    [SetUp]
    public void SetUp() => GitWizardLog.SilentMode = true;

    static MainViewModel CreateViewModel() => TestViewModels.Create();

    static GitWizardRepository Repo(string workingDirectory, params string[] remotes)
    {
        var repository = new GitWizardRepository(workingDirectory);
        repository.RemoteUrls.AddRange(remotes);
        return repository;
    }


    [Test]
    public void UpdateCompletedRepository_CallsUpdateOnMatchingNode()
    {
        var vm = CreateViewModel();
        var repo = Repo("C:/repos/alpha");
        vm.RepositoryList.AddRepository(repo, streaming: false);

        // After AddRepository, the node starts as Refreshing. Simulate completion.
        var node = vm.RepositoryList.Repositories[0];
        Assert.That(node.Status, Is.EqualTo(RefreshStatus.Refreshing),
            "Precondition: newly added node starts as Refreshing.");

        vm.RepositoryList.UpdateCompletedRepository(repo, streaming: false);

        // Update() should change status from Refreshing to Success (no error, no submodule issues).
        Assert.That(node.Status, Is.EqualTo(RefreshStatus.Success),
            "Update must transition the node to its computed status.");
    }

    [Test]
    public void UpdateCompletedRepository_UnknownPath_IsNoOp()
    {
        var vm = CreateViewModel();
        vm.RepositoryList.AddRepository(Repo("C:/repos/alpha"), streaming: false);

        // This should not throw or alter the list.
        vm.RepositoryList.UpdateCompletedRepository(Repo("C:/repos/unknown"), streaming: false);

        Assert.That(vm.RepositoryList.Repositories, Has.Count.EqualTo(1));
    }

    [Test]
    public void UpdateCompletedRepository_EmptyPath_IsNoOp()
    {
        var vm = CreateViewModel();

        // Should not throw.
        vm.RepositoryList.UpdateCompletedRepository(Repo(""), streaming: false);

        Assert.That(vm.RepositoryList.Repositories, Is.Empty);
    }

    [Test]
    public void UpdateCompletedRepository_RemovesRepoWhenFilterNoLongerMatches()
    {
        var vm = CreateViewModel();

        // Use a real temp repo that has pending changes so it matches PendingChanges filter.
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddUntrackedFile("dirty.txt");
        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        // At this point repo.HasPendingChanges should be true. Add it with filter on.
        vm.RepositoryList.ToggleFilter(FilterType.PendingChanges);
        vm.RepositoryList.AddRepository(repo, streaming: false);
        Assert.That(vm.RepositoryList.Repositories, Has.Count.EqualTo(1), "Precondition: dirty repo passes filter.");

        // Now simulate: the pending file is resolved and a refresh clears the flag.
        // Delete the untracked file and refresh again.
        File.Delete(Path.Combine(fixture.Path, "dirty.txt"));
        repo.Refresh();

        vm.RepositoryList.UpdateCompletedRepository(repo, streaming: false);

        Assert.That(vm.RepositoryList.Repositories, Is.Empty,
            "After update, a repo that no longer matches the active filter must be removed.");
    }

    [Test]
    public void UpdateCompletedRepository_RowHiddenBySearch_StaysHiddenWhenStatusFilterMatches()
    {
        var vm = CreateViewModel();
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddUntrackedFile("dirty.txt");
        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();
        vm.RepositoryList.ToggleFilter(FilterType.PendingChanges);
        vm.RepositoryList.SetSearchText("absent-from-every-path-9f3a");
        vm.RepositoryList.AddRepository(repo, streaming: false);
        Assert.That(vm.RepositoryList.Repositories, Is.Empty, "Precondition: search hides the tracked row.");

        vm.RepositoryList.UpdateCompletedRepository(repo, streaming: false);

        Assert.That(vm.RepositoryList.Repositories, Is.Empty,
            "A status update must not show a row the search hides.");
    }

    [TestCase(false, "", new[] { "C:/repos/alpha", "C:/repos/zulu" })]
    [TestCase(true, "", new[] { "C:/repos/zulu", "C:/repos/alpha" })]
    [TestCase(false, "ALPHA", new[] { "C:/repos/alpha" })]
    [TestCase(false, "widget", new string[0])]
    public async Task UpdateCompletedRepository_AddsRepoWhenFilterNewlyMatches(
        bool streaming, string searchText, string[] expectedPaths)
    {
        await using var viewModel = TestViewModels.Create();
        var repository = Repo("C:/repos/alpha");
        var laterRepository = Repo("C:/repos/zulu");
        laterRepository.HasPendingChanges = true;
        viewModel.RepositoryList.ToggleFilter(FilterType.PendingChanges);
        viewModel.RepositoryList.SetSearchText(searchText);
        viewModel.RepositoryList.AddRepository(laterRepository, streaming: false);
        viewModel.RepositoryList.AddRepository(repository, streaming: false);
        string[] expectedBefore = string.IsNullOrEmpty(searchText) ? ["C:/repos/zulu"] : [];
        Assert.That(viewModel.RepositoryList.Repositories.Select(node => node.WorkingDirectory), Is.EqualTo(expectedBefore));
        repository.HasPendingChanges = true;

        viewModel.RepositoryList.UpdateCompletedRepository(repository, streaming);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.RepositoryList.RepositoryMap["C:/repos/alpha"].Status, Is.EqualTo(RefreshStatus.Success));
            Assert.That(viewModel.RepositoryList.Repositories.Select(node => node.WorkingDirectory), Is.EqualTo(expectedPaths));
            Assert.That(viewModel.StatusHeader.HeaderText,
                Is.EqualTo($"Showing {expectedPaths.Length} of 2 repositories"));
        }
    }

    [Test]
    public void UpdateCompletedRepository_UpdatesGroupHeaders()
    {
        var vm = CreateViewModel();
        vm.RepositoryList.ToggleGroupMode(GroupMode.Drive);

        var repo = Repo("C:/repos/alpha");
        vm.RepositoryList.AddRepository(repo, streaming: false);

        // The group header's display text includes child status counts.
        var header = vm.RepositoryList.Repositories[0];
        Assert.That(header.IsGroupHeader, Is.True, "Precondition.");

        // Set an error on the repo, then update.
        repo.RefreshError = "Something went wrong";
        vm.RepositoryList.UpdateCompletedRepository(repo, streaming: false);

        // After UpdateCompletedRepository, the header's display text should be refreshed.
        // (The child node.Update() marks it Error, and the group header shows error counts.)
        Assert.That(header.DisplayText, Does.Contain("error"),
            "Group header display text must reflect updated child error counts.");
    }

    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void UpdateCompletedRepository_GroupedMembership_PreservesLiveScanWarning(bool startsDirty, bool endsDirty)
    {
        var vm = CreateViewModel();
        var repository = Repo("C:/repos/alpha");
        repository.HasPendingChanges = startsDirty;
        vm.RepositoryList.ToggleGroupMode(GroupMode.Drive);
        vm.RepositoryList.ToggleFilter(FilterType.PendingChanges);
        vm.RepositoryList.AddRepository(repository, streaming: false);
        const string warning = "Live scan error on D: watch failed";
        vm.StatusHeader.ShowLiveMessage(warning, hasScanErrors: true);

        repository.HasPendingChanges = endsDirty;
        vm.RepositoryList.UpdateCompletedRepository(repository, streaming: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(vm.StatusHeader.HeaderText, Is.EqualTo(warning));
            Assert.That(vm.RepositoryList.Repositories.SelectMany(header => header.Children)
                .Any(child => child.Repository == repository), Is.EqualTo(endsDirty));
        }
    }

    [TestCase(false, "", new[] { "alpha", "zulu" }, 1, TestName = "UpdateCompletedRepository_GroupedDrive_SortedAdmissionAndRepeatCompletion_Issue724")]
    [TestCase(true, "", new[] { "zulu", "alpha" }, 1, TestName = "UpdateCompletedRepository_GroupedDrive_StreamingAdmissionAppends_Issue724")]
    [TestCase(false, "ALPHA", new[] { "alpha" }, 1, TestName = "UpdateCompletedRepository_GroupedDrive_MatchingSearchCreatesGroup_Issue724")]
    [TestCase(false, "widget", new string[0], 0, TestName = "UpdateCompletedRepository_GroupedDrive_SearchExcludesNewlyDirtyNode_Issue724")]
    public async Task UpdateCompletedRepository_GroupedDrive_AdmitsMatchingNodeWithoutDuplicates(
        bool streaming, string searchText, string[] expectedSuffixes, int expectedGroups)
    {
        await using var viewModel = TestViewModels.Create();
        var root = Path.GetPathRoot(Environment.CurrentDirectory)!;
        var alphaPath = Path.Combine(root, "repos", "alpha");
        var zuluPath = Path.Combine(root, "repos", "zulu");
        var alpha = Repo(alphaPath);
        var zulu = Repo(zuluPath);
        zulu.HasPendingChanges = true;

        viewModel.RepositoryList.ToggleGroupMode(GroupMode.Drive);
        viewModel.RepositoryList.ToggleFilter(FilterType.PendingChanges);
        viewModel.RepositoryList.SetSearchText(searchText);
        viewModel.RepositoryList.AddRepository(zulu, streaming: false);
        viewModel.RepositoryList.AddRepository(alpha, streaming: false);
        foreach (var existingHeader in viewModel.RepositoryList.Repositories.Where(row => row.IsGroupHeader).ToArray())
        {
            viewModel.RepositoryList.ToggleGroupExpand(existingHeader);
        }

        alpha.HasPendingChanges = true;
        viewModel.RepositoryList.UpdateCompletedRepository(alpha, streaming);
        var statusBeforeRepeatCompletion = viewModel.StatusHeader.HeaderText;
        viewModel.RepositoryList.UpdateCompletedRepository(alpha, streaming);

        var expectedPaths = expectedSuffixes.Select(suffix => Path.Combine(root, "repos", suffix)).ToArray();
        var headers = viewModel.RepositoryList.Repositories.Where(row => row.IsGroupHeader).ToArray();
        var expectedVisibleRows = headers.SelectMany(header =>
            header.IsExpanded ? header.Children.Prepend(header) : [header]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(headers, Has.Length.EqualTo(expectedGroups));
            Assert.That(headers.SelectMany(header => header.Children).Select(row => row.WorkingDirectory),
                Is.EqualTo(expectedPaths));
            Assert.That(viewModel.RepositoryList.Repositories, Is.EqualTo(expectedVisibleRows));
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo(statusBeforeRepeatCompletion));
        }
    }

    [Test]
    public async Task UpdateCompletedRepository_GroupedDrive_LastChildLeavingRemovesHeaderAndKeepsUnrelatedExpandedGroup_Issue724()
    {
        await using var viewModel = TestViewModels.Create();
        var root = Path.GetPathRoot(Environment.CurrentDirectory)!;
        var leaving = Repo(Path.Combine(root, "repos", "alpha"));
        leaving.HasPendingChanges = true;
        var siblingA = Repo("relative/first");
        siblingA.HasPendingChanges = true;
        var siblingB = Repo("relative/second");
        siblingB.HasPendingChanges = true;

        viewModel.RepositoryList.ToggleGroupMode(GroupMode.Drive);
        viewModel.RepositoryList.ToggleFilter(FilterType.PendingChanges);
        viewModel.RepositoryList.AddRepository(leaving, streaming: false);
        viewModel.RepositoryList.AddRepository(siblingA, streaming: false);
        viewModel.RepositoryList.AddRepository(siblingB, streaming: false);

        var headersBefore = viewModel.RepositoryList.Repositories.Where(row => row.IsGroupHeader).ToArray();
        Assert.That(headersBefore, Has.Length.EqualTo(2));
        var unrelatedHeader = headersBefore.Single(header => header.GroupKey == "(unknown)");
        viewModel.RepositoryList.ToggleGroupExpand(headersBefore.Single(header => header != unrelatedHeader));

        // First collapse-state removal on the two-child group exercises collapsed sibling retention,
        // then expand the survivor and remove the sole child on the other drive.
        siblingB.HasPendingChanges = false;
        viewModel.RepositoryList.UpdateCompletedRepository(siblingB, streaming: false);
        viewModel.RepositoryList.ToggleGroupExpand(unrelatedHeader);

        leaving.HasPendingChanges = false;
        viewModel.RepositoryList.UpdateCompletedRepository(leaving, streaming: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.RepositoryList.Repositories.Where(row => row.IsGroupHeader),
                Is.EqualTo([unrelatedHeader]));
            Assert.That(unrelatedHeader.IsExpanded, Is.True);
            Assert.That(viewModel.RepositoryList.Repositories.Skip(1).Select(row => row.WorkingDirectory),
                Is.EqualTo(["relative/first"]));
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("3 repositories in 1 groups"));
            Assert.That(viewModel.RepositoryList.RepositoryMap.ContainsKey(leaving.WorkingDirectory!), Is.True);
            Assert.That(viewModel.RepositoryList.AllRepositories, Has.Count.EqualTo(3));
        }
    }

    [TestCase(true, 0, TestName = "UpdateCompletedRepository_GroupedWithQueuedRebuildSwap_LastChildCleanedLeavesZeroGroups_Issue724")]
    [TestCase(false, 1, TestName = "UpdateCompletedRepository_GroupedWithQueuedRebuildSwap_CleanChildDirtiedSurvivesSwap_Issue724")]
    public async Task UpdateCompletedRepository_GroupedWithQueuedRebuildSwap_ReconcilesMembership(
        bool startsDirty, int expectedGroups)
    {
        var dispatcher = new QueuedUiDispatcher(isOnUiThread: false);
        await using var viewModel = TestViewModels.Create(dispatcher: dispatcher);
        var root = Path.GetPathRoot(Environment.CurrentDirectory)!;
        var solePath = Path.Combine(root, "repos", "alpha");
        var soleRepository = Repo(solePath);
        soleRepository.HasPendingChanges = startsDirty;

        viewModel.RepositoryList.ToggleGroupMode(GroupMode.Drive);
        viewModel.RepositoryList.ToggleFilter(FilterType.PendingChanges);
        dispatcher.Drain();
        viewModel.RepositoryList.AddRepository(soleRepository, streaming: false);

        // Queue a rebuild swap off the UI thread (the boundary reached by debounced search or
        // CompleteRefresh), then complete a Live status transition before the swap executes.
        viewModel.RepositoryList.ApplyFilterAndGrouping();
        var pendingSwap = dispatcher.TakeNext();
        soleRepository.HasPendingChanges = !startsDirty;
        viewModel.RepositoryList.UpdateCompletedRepository(soleRepository, streaming: false);
        pendingSwap();

        string[] expectedPaths = expectedGroups == 1 ? [solePath] : [];
        var headers = viewModel.RepositoryList.Repositories.Where(row => row.IsGroupHeader).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(headers, Has.Length.EqualTo(expectedGroups));
            Assert.That(headers.All(header => header.Children.Count > 0), Is.True);
            Assert.That(headers.SelectMany(header => header.Children).Select(row => row.WorkingDirectory),
                Is.EqualTo(expectedPaths));
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo($"1 repositories in {expectedGroups} groups"));
        }
    }

    [Test]
    public async Task UpdateCompletedRepository_GroupedRemoteUrl_CrossesTwoChildThresholdBothWaysAfterGroupingExistingRows_Issue724()
    {
        await using var viewModel = TestViewModels.Create();
        var first = Repo("C:/repos/clone1", "https://example.com/shared.git", "https://example.com/solo.git");
        first.HasPendingChanges = true;
        var second = Repo("C:/repos/clone2", "https://example.com/shared");

        viewModel.RepositoryList.AddRepository(first, streaming: false);
        viewModel.RepositoryList.AddRepository(second, streaming: false);
        viewModel.RepositoryList.ToggleFilter(FilterType.PendingChanges);
        viewModel.RepositoryList.ToggleGroupMode(GroupMode.RemoteUrl);
        Assert.That(viewModel.RepositoryList.Repositories, Is.Empty,
            "Precondition: singleton remote groups stay pending after rebuilding existing rows.");

        second.HasPendingChanges = true;
        viewModel.RepositoryList.UpdateCompletedRepository(second, streaming: false);
        viewModel.RepositoryList.UpdateCompletedRepository(second, streaming: false);

        var promotedHeader = viewModel.RepositoryList.Repositories.Single(row => row.IsGroupHeader);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(promotedHeader.GroupKey, Is.EqualTo("example.com/shared"));
            Assert.That(promotedHeader.Children.Select(row => row.WorkingDirectory),
                Is.EqualTo(["C:/repos/clone1", "C:/repos/clone2"]));
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("2 repositories in 1 groups"));
        }

        viewModel.RepositoryList.ToggleGroupExpand(promotedHeader);
        first.HasPendingChanges = false;
        viewModel.RepositoryList.UpdateCompletedRepository(first, streaming: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.RepositoryList.Repositories, Is.Empty,
                "Demoting an expanded two-child remote group must remove both the header and its flat child rows.");
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("2 repositories in 0 groups"));
        }

        first.HasPendingChanges = true;
        viewModel.RepositoryList.UpdateCompletedRepository(first, streaming: false);

        var repromotedHeader = viewModel.RepositoryList.Repositories.Single(row => row.IsGroupHeader);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repromotedHeader.IsExpanded, Is.False);
            Assert.That(repromotedHeader.Children.Select(row => row.WorkingDirectory),
                Is.EqualTo(["C:/repos/clone1", "C:/repos/clone2"]));
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("2 repositories in 1 groups"));
        }
    }

    [Test]
    public async Task UpdateCompletedRepository_SubmoduleUnderGroupedFilter_DoesNotEnterTopLevelGroup_Issue724()
    {
        await using var viewModel = TestViewModels.Create();
        var parent = Repo("C:/repos/parent");
        parent.HasPendingChanges = true;
        var submodule = Repo("C:/repos/parent/external/lib");
        submodule.HasPendingChanges = true;

        viewModel.RepositoryList.ToggleGroupMode(GroupMode.Drive);
        viewModel.RepositoryList.ToggleFilter(FilterType.PendingChanges);
        viewModel.RepositoryList.AddRepository(parent, streaming: false);
        viewModel.RepositoryList.AddSubmodule(parent, submodule);

        viewModel.RepositoryList.UpdateCompletedRepository(submodule, streaming: false);

        var header = viewModel.RepositoryList.Repositories.Single(row => row.IsGroupHeader);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.RepositoryList.RepositoryMap[submodule.WorkingDirectory!].Status,
                Is.EqualTo(RefreshStatus.Success));
            Assert.That(header.Children.Select(row => row.WorkingDirectory), Is.EqualTo(["C:/repos/parent"]));
        }
    }

    [Test]
    public void UpdateCompletedRepository_WithRefreshError_FeedsErrorLog()
    {
        var vm = CreateViewModel();
        var repo = Repo("C:/repos/alpha");
        vm.RepositoryList.AddRepository(repo, streaming: false);

        repo.RefreshError = "Something went wrong";
        vm.RepositoryList.UpdateCompletedRepository(repo, streaming: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(vm.ErrorLog.Count, Is.EqualTo(1));
            var entry = vm.ErrorLog.Entries.Single();
            Assert.That(entry.Message, Is.EqualTo("Something went wrong"));
            Assert.That(entry.RepositoryPath, Is.EqualTo("C:/repos/alpha"));
        }
    }

    [Test]
    public void UpdateCompletedRepository_WithoutRefreshError_DoesNotFeedErrorLog()
    {
        var vm = CreateViewModel();
        var repo = Repo("C:/repos/alpha");
        vm.RepositoryList.AddRepository(repo, streaming: false);

        vm.RepositoryList.UpdateCompletedRepository(repo, streaming: false);

        Assert.That(vm.ErrorLog.Count, Is.Zero);
    }
}

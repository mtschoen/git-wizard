using GitWizard;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;
using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>
/// Exercises the positive display and filter states of <see cref="RepositoryNodeViewModel"/>.
/// Only the checkout test needs a working tree.
/// </summary>
public class RepositoryNodeViewModelStateTests
{
    static GitWizardRepository UninitializedSubmoduleRepository()
    {
        var repository = new GitWizardRepository("/x")
        {
            HasSubmoduleIssues = true,
            Submodules = new(StringComparer.Ordinal) { ["sub"] = null },
        };
        repository.SubmoduleHealth.Add("sub", new SubmoduleHealthInfo
        {
            Path = "sub",
            Status = SubmoduleHealthStatus.Uninitialized,
            Issues = ["sub is not initialized"],
        });
        return repository;
    }

    [Test]
    public void StatusColorHex_ReturnsDistinctColorForEachStatus()
    {
        var node = new RepositoryNodeViewModel(new GitWizardRepository("/x"));
        var colors = new Dictionary<RefreshStatus, string>();
        foreach (var status in Enum.GetValues<RefreshStatus>())
        {
            node.Status = status;
            colors[status] = node.StatusColorHex;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(colors[RefreshStatus.Success], Is.EqualTo("#28A745"));
            Assert.That(colors[RefreshStatus.Timeout], Is.EqualTo("#FFA500"));
            Assert.That(colors[RefreshStatus.Error], Is.EqualTo("#DC3545"));
            Assert.That(colors[RefreshStatus.SubmoduleIssue], Is.EqualTo("#8E44AD"));
            Assert.That(colors[RefreshStatus.Refreshing], Is.EqualTo("#808080"));
        }
    }

    [Test]
    public void PendingChanges_DrivesFilterAndDisplayDecoration()
    {
        var node = new RepositoryNodeViewModel(new GitWizardRepository("/x") { HasPendingChanges = true });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.MatchesFilter(FilterType.PendingChanges), Is.True);
            Assert.That(node.DisplayText, Does.Contain("*"),
                "A dirty working tree must decorate the row with the pending-changes marker.");
        }
    }

    [Test, Category("Slow")]
    public void SquashMergedLocalBranchWithPushedBase_BadgeFilterAndCliReasonAgreeOnUnpushed()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.AddOrigin();
        scenario.NewBranch("feature");
        scenario.Commit("feature.txt", "feature", "feature work");
        scenario.Checkout("main");
        scenario.SquashMerge("feature");
        scenario.Git("push", "-q", "origin", "main");
        var repository = new GitWizardRepository(scenario.Path);
        repository.Refresh(allBranches: true, computeLocalCommitCount: true);
        var report = new GitWizardReport();
        report.Repositories[scenario.Path] = repository;

        var node = new RepositoryNodeViewModel(repository);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.LocalOnlyBranchCount, Is.Zero, "the only local-only branch is merged into the base");
            Assert.That(repository.LocalOnlyCommits, Is.True, "the feature commit is on no remote ref even though its content reached the pushed base");
            Assert.That(node.DisplayText, Does.Contain("\u2191"), "row badge");
            Assert.That(GitWizardSummary.FromReport(report).Unpushed, Is.EqualTo(1), "CLI reason");
            Assert.That(node.MatchesFilter(FilterType.LocalOnlyCommits), Is.True, "UI filter");
        }
    }

    [TestCase(30, false)]
    [TestCase(31, true)]
    public void StaleBoundary_BadgeFilterAndCliReasonAgree(int daysSinceLastCommit, bool expectedStale)
    {
        var repository = new GitWizardRepository("/x") { DaysSinceLastCommit = daysSinceLastCommit };
        var report = new GitWizardReport();
        report.Repositories["/x"] = repository;

        var node = new RepositoryNodeViewModel(repository);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.IsStale, Is.EqualTo(expectedStale));
            Assert.That(node.MatchesFilter(FilterType.Stale), Is.EqualTo(expectedStale));
            Assert.That(node.DisplayText.Contains($"({daysSinceLastCommit}d)"), Is.EqualTo(expectedStale));
            Assert.That(GitWizardSummary.FromReport(report).Stale, Is.EqualTo(expectedStale ? 1 : 0));
        }
    }

    [Test]
    public void StaleRepo_DrivesFilterAndDisplayDecoration()
    {
        var node = new RepositoryNodeViewModel(new GitWizardRepository("/x") { DaysSinceLastCommit = 60 });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.MatchesFilter(FilterType.Stale), Is.True);
            Assert.That(node.DisplayText, Does.Contain("d)"),
                "A stale repo (>30 days) must show its day count in the row label.");
        }
    }

    [Test]
    public void RecentRepo_DoesNotMatchStaleFilter()
    {
        var node = new RepositoryNodeViewModel(new GitWizardRepository("/x") { DaysSinceLastCommit = 1 });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.MatchesFilter(FilterType.Stale), Is.False);
            Assert.That(node.DisplayText, Does.Not.Contain("d)"));
        }
    }

    [Test]
    public void DetachedHeadWithMatchingBranch_DrivesFilterAndDisplay()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using (var checkout = new Repository(fixture.Path))
        {
            Commands.Checkout(checkout, checkout.Head.Tip);
        }

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();
        var node = new RepositoryNodeViewModel(repository);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.HasMatchingBranch, Is.True);
            Assert.That(node.MatchingBranchName, Is.AnyOf("main", "master"));
            Assert.That(node.MatchesFilter(FilterType.DetachedHead), Is.True);
            Assert.That(node.DisplayText, Does.Contain(node.MatchingBranchName),
                "A detached HEAD with a known branch must show that branch in the row label.");
        }
    }

    [Test]
    public void MergedBranch_DrivesDownstreamFilterAndDisplayDecoration()
    {
        var node = new RepositoryNodeViewModel(new GitWizardRepository("/x")
        {
            Branches = [new BranchInfo { Name = "feature", IsMerged = true }],
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.MatchesFilter(FilterType.DownstreamBranches), Is.True);
            Assert.That(node.PruneBadgeText, Does.Contain("1 merged"),
                "A repo with a merged downstream branch must show the merged-branch count.");
        }
    }

    [Test]
    public void BehindRemote_DrivesFilterDisplayDecorationAndTooltip()
    {
        var node = new RepositoryNodeViewModel(new GitWizardRepository("/x")
        {
            CurrentBranch = "main",
            BehindRemoteCount = 1,
            LastFetchTime = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero),
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.MatchesFilter(FilterType.BehindRemote), Is.True);
            Assert.That(node.DisplayText, Does.Contain("↓(1)"),
                "A repo behind its remote must show the behind-remote count in the row label.");
            Assert.That(node.BehindRemoteTooltip, Does.Contain("1 commit behind main's upstream"));
            Assert.That(node.BehindRemoteTooltip, Does.Contain("last fetch"),
                "The tooltip must cite the fetch timestamp so a stale comparison is visible.");
        }
    }

    [Test]
    public void NotBehindRemote_HasNoBehindRemoteTooltip()
    {
        var node = new RepositoryNodeViewModel(new GitWizardRepository("/x"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.MatchesFilter(FilterType.BehindRemote), Is.False);
            Assert.That(node.BehindRemoteTooltip, Is.Null);
        }
    }

    [Test]
    public void MyRepositories_MatchesAuthoredEmail()
    {
        var node = new RepositoryNodeViewModel(new GitWizardRepository("/x")
        {
            AuthorEmails = new(StringComparer.OrdinalIgnoreCase) { "test@example.com" },
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.MatchesFilter(FilterType.MyRepositories, "test@example.com"), Is.True,
                "The repo's author email must satisfy the My-Repositories filter.");
            Assert.That(node.MatchesFilter(FilterType.MyRepositories, "someone-else@example.com"), Is.False);
        }
    }

    [Test]
    public void UninitializedSubmodule_DrivesSubmoduleFilters()
    {
        var node = new RepositoryNodeViewModel(UninitializedSubmoduleRepository());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.MatchesFilter(FilterType.SubmoduleUninitialized), Is.True);
            Assert.That(node.MatchesFilter(FilterType.SubmoduleConfigIssue), Is.False);
            Assert.That(node.MatchesFilter(FilterType.SubmoduleCheckout), Is.False);
        }
    }

    [Test]
    public void SubmoduleIssueTooltip_ListsIssuesWhenPresent()
    {
        var node = new RepositoryNodeViewModel(UninitializedSubmoduleRepository())
        {
            Status = RefreshStatus.SubmoduleIssue,
        };

        Assert.That(node.StatusTooltip, Is.EqualTo("Submodule issues:\nsub is not initialized"));
    }

    [Test]
    public void SubmoduleIssueTooltip_FallsBackWhenNoHealthEntries()
    {
        var node = new RepositoryNodeViewModel(new GitWizardRepository("/x"))
        {
            Status = RefreshStatus.SubmoduleIssue,
        };

        Assert.That(node.StatusTooltip, Is.EqualTo("Submodule issue"),
            "With no submodule-health entries the tooltip uses the generic fallback.");
    }

    [Test]
    public void Update_DerivesTimeoutAndErrorStatusFromRefreshError()
    {
        var timedOut = new GitWizardRepository("/x") { RefreshError = "Timed out after 5s" };
        var errored = new GitWizardRepository("/y") { RefreshError = "fatal: boom" };

        var timeoutNode = new RepositoryNodeViewModel(timedOut);
        var errorNode = new RepositoryNodeViewModel(errored);
        timeoutNode.Update();
        errorNode.Update();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeoutNode.Status, Is.EqualTo(RefreshStatus.Timeout));
            Assert.That(errorNode.Status, Is.EqualTo(RefreshStatus.Error));
        }
    }

    [Test]
    public void UnknownStatus_FallsBackToTheNeutralPresentation()
    {
        var node = new RepositoryNodeViewModel(new GitWizardRepository("/x")) { Status = (RefreshStatus)99 };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node.StatusColorHex, Is.EqualTo("#808080"));
            Assert.That(node.StatusIcon, Is.Empty);
            Assert.That(node.StatusTooltip, Is.Empty);
        }
    }

    [TestCase((FilterType)(1 << 20), true)]
    [TestCase((FilterType)(1 << 20) | FilterType.Stashes, false)]
    public void MatchesFilter_UnrecognizedBits_DoNotAffectMatching(FilterType filter, bool expected)
    {
        var node = new RepositoryNodeViewModel(new GitWizardRepository("/x"));

        Assert.That(node.MatchesFilter(filter), Is.EqualTo(expected));
    }

    [Test]
    public void JustCopied_SettingTheCurrentValueRaisesNoChange()
    {
        var node = new RepositoryNodeViewModel(new GitWizardRepository("/x"));
        var changes = new List<string?>();
        node.PropertyChanged += (_, arguments) => changes.Add(arguments.PropertyName);

        node.JustCopied = false;
        node.JustCopied = true;
        node.JustCopied = true;

        Assert.That(changes, Is.EqualTo([nameof(RepositoryNodeViewModel.JustCopied)]));
    }
}

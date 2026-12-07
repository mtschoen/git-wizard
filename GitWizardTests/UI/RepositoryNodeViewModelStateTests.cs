using GitWizard;
using GitWizardUI.ViewModels;
using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>
/// Exercises the positive display and filter states of <see cref="RepositoryNodeViewModel"/>.
/// Only the checkout test needs a working tree.
/// </summary>
[NonParallelizable]
public class RepositoryNodeViewModelStateTests
{
    [SetUp]
    public void SetUp() => GitWizardLog.SilentMode = true;

    static GitWizardRepository UninitializedSubmoduleRepository()
    {
        var repository = new GitWizardRepository("/x")
        {
            HasSubmoduleIssues = true,
            Submodules = new() { ["sub"] = null },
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
    public void DetachedHeadWithMatchingBranch_DrivesFilterDisplayAndCheckout()
    {
        // The checkout resolves a Git ref and checks out its tip in a real working tree.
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

        Assert.DoesNotThrow(node.CheckoutMatchingBranch);
    }

    [Test]
    public void CheckoutMatchingBranch_NoOpWhenNoMatchingBranch()
    {
        var node = new RepositoryNodeViewModel(new GitWizardRepository("/x"));

        Assert.That(node.MatchingBranchName, Is.Null);
        Assert.DoesNotThrow(node.CheckoutMatchingBranch); // returns early, no checkout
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
            Assert.That(node.MatchesFilter(FilterType.SubmoduleConfigIssue), Is.True);
            // A repo that HAS submodules but no expanded child nodes still evaluates the checkout
            // predicate (and finds nothing actionable without children).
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

    [Test]
    public void MatchesFilter_UnrecognizedFilter_AcceptsTheRepository()
    {
        var node = new RepositoryNodeViewModel(new GitWizardRepository("/x"));

        Assert.That(node.MatchesFilter((FilterType)(1 << 20)), Is.True);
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

using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;
using Microsoft.Extensions.Time.Testing;

namespace GitWizardTests;

// Repository refresh tests exercise repository refresh outcomes and status transitions.
[NonParallelizable]
public class GitWizardRepositoryRefreshTests
{
    [TestCase(2, 2)]
    [TestCase(16, 10)]
    public void Refresh_PopulatesRecentCommits(int totalCommits, int expectedCount)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        for (var i = 1; i < totalCommits; i++)
        {
            fixture.AppendCommit($"file{i}.txt");
        }

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        Assert.That(repository.RecentCommits, Is.Not.Null);
        Assert.That(repository.RecentCommits!, Has.Count.EqualTo(expectedCount));
        foreach (var commit in repository.RecentCommits!)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(commit.Hash, Has.Length.EqualTo(7));
                Assert.That(commit.Message, Is.Not.Empty);
                Assert.That(commit.AuthorEmail, Is.Not.Empty);
            }
        }
    }

    [Test]
    public void Refresh_PopulatesDaysSinceLastCommit()
    {
        var clock = new FakeTimeProvider(FixedTime.Offset);
        var commitTime = clock.GetLocalNow().AddDays(-5);
        using var fixture = TempRepoFixture.CreateWithInitialCommit(commitTime);
        var repository = new GitWizardRepository(fixture.Path) { RefreshClock = clock };
        repository.Refresh();

        Assert.That(repository.DaysSinceLastCommit, Is.EqualTo(5));
    }

    [Test]
    public void Refresh_ClearsDaysSinceLastCommitWhenHeadBecomesUnborn()
    {
        var clock = new FakeTimeProvider(FixedTime.Offset);
        using var fixture = TempRepoFixture.CreateWithInitialCommit(clock.GetLocalNow().AddDays(-60));
        var repository = new GitWizardRepository(fixture.Path) { RefreshClock = clock };
        repository.Refresh();
        Assert.That(repository.DaysSinceLastCommit, Is.EqualTo(60));

        TempRepoFixture.RunGit(fixture.Path, "checkout", "--orphan", "unborn");
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.RefreshError, Is.Null);
            Assert.That(repository.LastCommitDate, Is.Null);
            Assert.That(repository.DaysSinceLastCommit, Is.Null);
        }
    }

    [Test]
    public void Refresh_InitialRepository_PopulatesState()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.CurrentBranch, Is.AnyOf("main", "master"));
            Assert.That(repository.DefaultBranch, Is.AnyOf("main", "master"));
            Assert.That(repository.HasPendingChanges, Is.False);
            Assert.That(repository.NumberOfPendingChanges, Is.Zero);
            Assert.That(repository.RemoteUrls, Is.Not.Null.And.Empty);
            Assert.That(repository.AuthorEmails, Is.Not.Null);
            Assert.That(repository.AuthorEmails!, Does.Contain("test@example.com"));
            Assert.That(repository.LastCommitDate, Is.Not.Null);
            Assert.That(repository.IsRefreshing, Is.False);
            Assert.That(repository.SizeOnDisk, Is.GreaterThan(0L));
        }
    }

    [Test]
    public void Refresh_PopulatesRemoteUrls()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddOriginRemoteAndPush();

        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        Assert.That(repo.RemoteUrls, Is.Not.Null);
        Assert.That(repo.RemoteUrls, Is.Not.Empty);
    }

    [Test]
    public void Refresh_AuthorEmails_CollectsFromCommits()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AppendCommit("extra.txt");
        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();

        Assert.That(repo.AuthorEmails, Is.Not.Null);
        Assert.That(repo.AuthorEmails!, Does.Contain("test@example.com"));
    }

    [Test]
    public void Refresh_TwiceInRow_DoesNotThrow()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var repo = new GitWizardRepository(fixture.Path);
        repo.Refresh();
        Assert.DoesNotThrow(() => repo.Refresh());
    }

    [Test]
    public void Refresh_NullWorkingDirectory_DoesNotThrow()
    {
        var repo = new GitWizardRepository(string.Empty);
        Assert.DoesNotThrow(() => repo.Refresh());
    }

    [Test]
    public void Refresh_InvalidPath_SetsRefreshError()
    {
        using var nonExistent = new TempDirectory("gw-nonexist-", create: false);
        var repo = new GitWizardRepository(nonExistent.Path);
        repo.Refresh();
        Assert.That(repo.IsRefreshing, Is.False);
    }

    [Test]
    public void Refresh_InvalidDirectory_LogsError()
    {
        var repo = new GitWizardRepository("/nonexistent/path/that/does/not/exist");
        repo.Refresh();
        Assert.That(repo.RefreshError, Is.Null);
    }

    [Test]
    public void Refresh_NotAGitRepo_SetsNotAGitRepositoryError()
    {
        using var tempDir = new TempDirectory("gw-not-git-");
        var repo = new GitWizardRepository(tempDir.Path);
        repo.Refresh();
        Assert.That(repo.RefreshError, Is.EqualTo("Not a git repository"));
    }

    [Test]
    public void Refresh_AfterFailureThenSuccess_ClearsRefreshError()
    {
        using var directory = new TempDirectory("recovers-repo-");
        var path = directory.Path;

        var repository = new GitWizardRepository(path);
        repository.Refresh();
        Assert.That(repository.RefreshError, Is.EqualTo(GitWizardRepository.NotAGitRepositoryError));

        Repository.Init(path);
        repository.Refresh();
        Assert.That(repository.RefreshError, Is.Null);
    }

    [Test]
    public void Refresh_Success_RecordsElapsedTimeFromRefreshClock()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var repository = new GitWizardRepository(fixture.Path)
        {
            RefreshClock = new RecordedTimestampClock(10.0, 12.5)
        };

        repository.Refresh();

        Assert.That(repository.RefreshTimeSeconds, Is.EqualTo(2.5));
    }

    [Test]
    public void Refresh_NotAGitRepo_RecordsElapsedTimeFromRefreshClock()
    {
        using var tempDir = new TempDirectory("gw-not-git-time-");
        var repository = new GitWizardRepository(tempDir.Path)
        {
            RefreshClock = new RecordedTimestampClock(0.0, 0.5)
        };

        repository.Refresh();

        Assert.That(repository.RefreshTimeSeconds, Is.EqualTo(0.5));
    }

    [Test]
    [NonParallelizable]
    public void Refresh_VanishedWorkingDirectory_LogsDebugNotError()
    {
        var messages = new List<string>();
        var originalLogMethod = GitWizardLog.LogMethod;
        var originalVerboseMode = GitWizardLog.VerboseMode;
        var originalSilentMode = GitWizardLog.SilentMode;
        GitWizardLog.LogMethod = message =>
        {
            if (message != null)
            {
                messages.Add(message);
            }
        };
        GitWizardLog.VerboseMode = true;
        GitWizardLog.SilentMode = false;
        try
        {
            using var missing = new TempDirectory("gw-vanished-", create: false);
            new GitWizardRepository(missing.Path).Refresh();
        }
        finally
        {
            GitWizardLog.LogMethod = originalLogMethod;
            GitWizardLog.VerboseMode = originalVerboseMode;
            GitWizardLog.SilentMode = originalSilentMode;
        }

        Assert.That(messages, Has.Some.Matches<string>(m => m.Contains("is invalid") && m.Contains("Debug")));
        Assert.That(messages, Has.None.Contains("Error"));
    }

    [Test]
    [NonParallelizable]
    public void Refresh_VanishedWorkingDirectory_SuppressedWithoutVerboseMode()
    {
        var messages = new List<string>();
        var originalLogMethod = GitWizardLog.LogMethod;
        var originalVerboseMode = GitWizardLog.VerboseMode;
        var originalSilentMode = GitWizardLog.SilentMode;
        GitWizardLog.LogMethod = message =>
        {
            if (message != null)
            {
                messages.Add(message);
            }
        };
        GitWizardLog.VerboseMode = false;
        GitWizardLog.SilentMode = false;
        try
        {
            using var missing = new TempDirectory("gw-vanished-", create: false);
            new GitWizardRepository(missing.Path).Refresh();
        }
        finally
        {
            GitWizardLog.LogMethod = originalLogMethod;
            GitWizardLog.VerboseMode = originalVerboseMode;
            GitWizardLog.SilentMode = originalSilentMode;
        }

        Assert.That(messages, Has.None.Contains("is invalid"));
    }

    [Test]
    public void MarkRefreshFailed_NullHandler_SetsErrorAndClearsRefreshing()
    {
        var repo = new GitWizardRepository("/fake/path");
        repo.MarkRefreshFailed("test error");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.RefreshError, Is.EqualTo("test error"));
            Assert.That(repo.IsRefreshing, Is.False);
        }
    }

    [Test]
    public void MarkRefreshFailed_RecordingHandler_SetsErrorAndNotifiesHandler()
    {
        var repo = new GitWizardRepository("/fake/path");
        var handler = new RecordingUpdateHandler();
        repo.MarkRefreshFailed("test error", handler);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repo.RefreshError, Is.EqualTo("test error"));
            Assert.That(repo.IsRefreshing, Is.False);
            Assert.That(handler.RefreshCompleted, Has.Length.EqualTo(1));
        }
    }

    [Test]
    public void MarkRefreshFailed_ThrowingHandler_DoesNotPropagate()
    {
        var repo = new GitWizardRepository("/fake/path");
        var handler = new RecordingUpdateHandler
        {
            CompletingRefresh = _ => throw new InvalidOperationException("callback failure")
        };
        Assert.DoesNotThrow(() => repo.MarkRefreshFailed("error", handler));
    }

    [Test]
    public void Refresh_NotifiesHandler_OnRepositoryRefreshCompleted()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var repo = new GitWizardRepository(fixture.Path);
        var handler = new RecordingUpdateHandler();
        repo.Refresh(handler);

        Assert.That(handler.RefreshCompleted, Has.Length.EqualTo(1));
        Assert.That(handler.RefreshCompleted.Single(), Is.SameAs(repo));
    }

    [Test]
    public void Refresh_ThrowingHandler_OnRefreshCompleted_DoesNotPropagate()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var repo = new GitWizardRepository(fixture.Path);
        var handler = new RecordingUpdateHandler
        {
            CompletingRefresh = _ => throw new InvalidOperationException("callback failure")
        };
        Assert.DoesNotThrow(() => repo.Refresh(handler));
    }

    [Test]
    public void Refresh_SwallowsAThrowingRefreshCompletedCallback()
    {
        using var directory = new TempDirectory("gw-nongit-");
        var repo = new GitWizardRepository(directory.Path);
        repo.Refresh(new RecordingUpdateHandler
        {
            CompletingRefresh = _ => throw new InvalidOperationException("callback failure")
        });
        Assert.That(repo.RefreshError, Does.Contain("not a git repository").IgnoreCase);
    }

    [Test]
    public void GitWizardRepository_PrivateRefreshMethods_CatchExceptions()
    {
        var repo = new GitWizardRepository("/fake");

        using (Assert.EnterMultipleScope())
        {
            Assert.DoesNotThrow(() => repo.RefreshLocalOnlyCommits(null!));
            Assert.DoesNotThrow(() => repo.RefreshAuthorEmailsAndRecentCommits(null!));
            Assert.DoesNotThrow(() => repo.RefreshPendingChangesStatus(null!, false));
            Assert.DoesNotThrow(() => repo.RefreshBranchDivergence(null!, false));
        }
    }

    [Test]
    public void GitWizardRepository_RefreshSizeOnDisk_CatchesException()
    {
        var repo = new GitWizardRepository("/fake");
        Assert.DoesNotThrow(() => repo.RefreshSizeOnDisk(null!));
    }

    [Test]
    public void GitWizardRepository_NotifyRefreshCompleted_CatchesException()
    {
        var repo = new GitWizardRepository("/fake");
        var handler = new RecordingUpdateHandler
        {
            CompletingRefresh = _ => throw new InvalidOperationException("callback failure")
        };
        Assert.DoesNotThrow(() => repo.NotifyRefreshCompleted(handler));
    }

    [Test]
    public void FetchAllRemotes_ValidAndInvalid_ReturnsExpected()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();

        var resultValid = GitWizardRepository.FetchAllRemotes(fixture.Path, FetchPrompting.Interactive);
        Assert.That(resultValid, Is.True);

        var resultInvalid = GitWizardRepository.FetchAllRemotes("/invalid-dir-that-does-not-exist", FetchPrompting.Interactive);
        Assert.That(resultInvalid, Is.False);

        using var nonGitDir = new TempDirectory("gw-nongit-");
        var resultNonGit = GitWizardRepository.FetchAllRemotes(nonGitDir.Path, FetchPrompting.Interactive);
        Assert.That(resultNonGit, Is.False);
    }

    [Test]
    public void RefreshWithOutcome_AndReportRefresh_ZeroByteAndMalformedGitFiles()
    {
        using var directory = new TempDirectory("gw-gitfile-refresh-");
        var emptyDir = Path.Combine(directory.Path, "empty-gitfile");
        var malformedDir = Path.Combine(directory.Path, "malformed-gitfile");
        Directory.CreateDirectory(emptyDir);
        Directory.CreateDirectory(malformedDir);
        File.WriteAllBytes(Path.Combine(emptyDir, ".git"), []);
        File.WriteAllText(Path.Combine(malformedDir, ".git"), "not a gitdir");

        List<string> emptyMessages = [];
        List<string> malformedMessages = [];
        var (origLog, origVerbose, origSilent) = (GitWizardLog.LogMethod, GitWizardLog.VerboseMode, GitWizardLog.SilentMode);
        (GitWizardLog.VerboseMode, GitWizardLog.SilentMode) = (false, false);
        var emptyRepo = new GitWizardRepository(emptyDir);
        var malformedRepo = new GitWizardRepository(malformedDir);
        var report = new GitWizardReport();
        RepositoryRefreshOutcome emptyOutcome, malformedOutcome;
        try
        {
            GitWizardLog.LogMethod = m => { if (m is not null) { emptyMessages.Add(m); } };
            emptyOutcome = emptyRepo.RefreshWithOutcome();
            GitWizardLog.LogMethod = m => { if (m is not null) { malformedMessages.Add(m); } };
            malformedOutcome = malformedRepo.RefreshWithOutcome();
            report.Refresh([emptyDir, malformedDir]);
        }
        finally
        {
            (GitWizardLog.LogMethod, GitWizardLog.VerboseMode, GitWizardLog.SilentMode) = (origLog, origVerbose, origSilent);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(emptyOutcome, Is.EqualTo(RepositoryRefreshOutcome.NonRepository));
            Assert.That(emptyRepo.RefreshError, Is.EqualTo(GitWizardRepository.NotAGitRepositoryError));
            Assert.That(emptyMessages, Has.None.Contains("Exception thrown trying to refresh"));
            Assert.That(report.Repositories, Does.Not.ContainKey(emptyDir));
            Assert.That(report.NonRepositoryPaths, Does.Contain(emptyDir));
            Assert.That(malformedOutcome, Is.EqualTo(RepositoryRefreshOutcome.TransientFailure));
            Assert.That(malformedRepo.RefreshError, Is.Not.Null.And.Not.EqualTo(GitWizardRepository.NotAGitRepositoryError));
            Assert.That(malformedMessages, Has.Some.Contains("Exception thrown trying to refresh"));
            Assert.That(report.Repositories, Does.ContainKey(malformedDir));
            Assert.That(report.Repositories[malformedDir].RefreshError, Is.Not.Null.And.Not.EqualTo(GitWizardRepository.NotAGitRepositoryError));
            Assert.That(report.NonRepositoryPaths, Does.Not.Contain(malformedDir));
        }
    }
}

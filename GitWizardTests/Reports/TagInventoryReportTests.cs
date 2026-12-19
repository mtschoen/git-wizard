using System.Text.Json;
using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

[TestFixture]
public class TagInventoryReportTests
{
    [Test]
    public void IsTagMatch_PatternWildcards_BehavesCorrectly()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(GlobPattern.IsMatch("v1.0.0", "*"), Is.True);
            Assert.That(GlobPattern.IsMatch("archive/2026-01", "archive/*"), Is.True);
            Assert.That(GlobPattern.IsMatch("archive/foo/bar", "archive/*"), Is.True);
            Assert.That(GlobPattern.IsMatch("release/1.0", "archive/*"), Is.False);
            Assert.That(GlobPattern.IsMatch("v1.0", "v1.?"), Is.True);
            Assert.That(GlobPattern.IsMatch("v1.00", "v1.?"), Is.False);
            Assert.That(GlobPattern.IsMatch("v1.0.0", "v1.0.0"), Is.True);
            Assert.That(GlobPattern.IsMatch("v1.0.1", "v1.0.0"), Is.False);
        }
    }

    [Test]
    public void Scan_WithMatchingAndNonMatchingTags_FiltersCorrectly()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        repo.AddTag("archive/old-release");
        repo.AddTag("v1.0.0");

        var report = TagInventoryReport.Scan([repo.Path], matchPattern: "archive/*", remoteTagFetcher: _ => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>()));

        Assert.That(report.Repositories, Has.Count.EqualTo(1));
        var repoItem = report.Repositories[0];
        Assert.That(repoItem.Tags, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repoItem.Tags[0].Name, Is.EqualTo("archive/old-release"));
            Assert.That(repoItem.Tags[0].CommitSha, Is.Not.Empty);
            Assert.That(repoItem.Tags[0].ExistsOnRemote, Is.False);
        }
    }

    [Test]
    public void Scan_OmitsRepositoryWithNoMatchingTags()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        repo.AddTag("v1.0.0");

        var report = TagInventoryReport.Scan([repo.Path], matchPattern: "archive/*", remoteTagFetcher: _ => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>()));

        Assert.That(report.Repositories, Is.Empty);
    }

    [Test]
    public void Scan_ChecksRemoteTagPresence()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        repo.AddOriginRemoteAndPush();
        repo.AddTag("archive/reaped-on-remote");
        repo.AddTag("archive/still-on-remote");

        // Mock remote tag fetcher returning only still-on-remote
        var report = TagInventoryReport.Scan([repo.Path], matchPattern: "archive/*", remoteTagFetcher: MockFetcher);

        Assert.That(report.Repositories, Has.Count.EqualTo(1));
        var repoItem = report.Repositories[0];
        Assert.That(repoItem.Tags, Has.Count.EqualTo(2));

        var reapedTag = repoItem.Tags.First(t => t.Name == "archive/reaped-on-remote");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reapedTag.ExistsOnRemote, Is.False);
            Assert.That(reapedTag.Remotes, Is.Empty);
        }

        var presentTag = repoItem.Tags.First(t => t.Name == "archive/still-on-remote");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(presentTag.ExistsOnRemote, Is.True);
            Assert.That(presentTag.Remotes, Does.Contain("origin"));
        }
        return;

        Task<IReadOnlySet<string>> MockFetcher(string _)
        {
            IReadOnlySet<string> remoteTags = new HashSet<string>(StringComparer.Ordinal)
            {
                "archive/still-on-remote"
            };
            return Task.FromResult(remoteTags);
        }
    }

    [Test]
    public void Scan_SerializesToJsonWithSchemaVersion()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        repo.AddTag("v1.0.0");

        var report = TagInventoryReport.Scan([repo.Path], matchPattern: "*", remoteTagFetcher: _ => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>()));

        var json = JsonSerializer.Serialize(report);
        Assert.That(json, Does.Contain("\"SchemaVersion\":\"1.0\""));
        Assert.That(json, Does.Contain("\"MatchPattern\":\"*\""));
        Assert.That(json, Does.Contain("v1.0.0"));
    }

    [Test]
    public async Task FetchRemoteTagsAsync_RealBareOrigin_ParsesLightweightAndAnnotatedTags()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        repo.AddOriginRemoteAndPush();
        repo.AddTagAndPush("v1.0.0");
        repo.AddAnnotatedTagAndPush("v2.0.0", "Release 2.0");

        string originUrl;
        using (var libgitRepo = new Repository(repo.Path))
        {
            originUrl = libgitRepo.Network.Remotes["origin"].Url;
        }

        var tags = await TagInventoryReport.FetchRemoteTagsAsync(originUrl);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tags, Does.Contain("v1.0.0"));
            Assert.That(tags, Does.Contain("v2.0.0"));
            Assert.That(tags, Does.Not.Contain("v2.0.0^{}"));
        }
    }

    [Test]
    public void Scan_UnreachableRemote_ReportsRepositoryError_Issue792()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        using var scratch = new TempDirectory();
        var missingRemotePath = Path.Combine(scratch.Path, "nonexistent-remote.git");
        using (var gitRepository = new Repository(repo.Path))
        {
            gitRepository.Network.Remotes.Add("origin", missingRemotePath);
        }

        repo.AddTag("demo-one");

        var report = TagInventoryReport.Scan([repo.Path], matchPattern: "demo-*");

        var repositoryItem = report.Repositories.Single();
        var tag = repositoryItem.Tags.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repositoryItem.Error, Is.Not.Null.And.Not.Empty);
            Assert.That(tag.Name, Is.EqualTo("demo-one"));
            Assert.That(tag.ExistsOnRemote, Is.False);
            Assert.That(tag.Remotes, Is.Empty);
        }
    }

    [Test]
    public void Scan_RealOriginWithoutMock_ResolvesRemotePresence()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        repo.AddOriginRemoteAndPush();
        repo.AddTagAndPush("archive/still-on-remote");
        repo.AddTag("archive/reaped-on-remote");

        var report = TagInventoryReport.Scan([repo.Path], matchPattern: "archive/*");

        Assert.That(report.Repositories, Has.Count.EqualTo(1));
        var repoItem = report.Repositories[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repoItem.Error, Is.Null);
            Assert.That(repoItem.Tags, Has.Count.EqualTo(2));
        }

        var reapedTag = repoItem.Tags.First(t => t.Name == "archive/reaped-on-remote");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reapedTag.ExistsOnRemote, Is.False);
            Assert.That(reapedTag.Remotes, Is.Empty);
        }

        var presentTag = repoItem.Tags.First(t => t.Name == "archive/still-on-remote");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(presentTag.ExistsOnRemote, Is.True);
            Assert.That(presentTag.Remotes, Does.Contain("origin"));
        }
    }

    [Test]
    public void Scan_BlankMatchPattern_ListsEveryTag()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        repo.AddTag("v1.0.0");

        var report = TagInventoryReport.Scan([repo.Path], matchPattern: "  ", remoteTagFetcher: _ => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.MatchPattern, Is.EqualTo("*"));
            Assert.That(report.Repositories.Single().Tags.Single().Name, Is.EqualTo("v1.0.0"));
        }
    }

    [Test]
    public void Scan_MalformedRepositoryConfiguration_ReportsErrorInsteadOfAborting()
    {
        using var repository = TempRepoFixture.CreateWithInitialCommit();
        repository.AddTag("v1.0.0");
        File.WriteAllText(Path.Combine(repository.Path, ".git", "config"), "[broken");

        var report = TagInventoryReport.Scan([repository.Path]);

        Assert.That(report.Repositories.Single().Error, Is.Not.Empty);
    }

    [Test]
    public void Scan_PathThatIsNotARepository_IsOmitted()
    {
        using var notARepository = new TempDirectory();

        var report = TagInventoryReport.Scan([notARepository.Path]);

        Assert.That(report.Repositories, Is.Empty);
    }

    [Test]
    public void Scan_RemoteLookupFailure_IsReportedOnTheRepositoryItem()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        using (var gitRepository = new Repository(repo.Path))
        {
            gitRepository.Network.Remotes.Add("alpha", "https://alpha.example.invalid/repo.git");
            gitRepository.Network.Remotes.Add("omega", "https://omega.example.invalid/repo.git");
        }

        repo.AddTag("v1.0.0");

        var report = TagInventoryReport.Scan([repo.Path],
            remoteTagFetcher: url => throw new InvalidOperationException(
                url.Contains("alpha", StringComparison.Ordinal) ? "remote exploded" : "second failure"));

        var repositoryItem = report.Repositories.Single();
        var tag = repositoryItem.Tags.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repositoryItem.Error, Is.EqualTo("remote exploded"));
            Assert.That(tag.Name, Is.EqualTo("v1.0.0"));
            Assert.That(tag.ExistsOnRemote, Is.False);
            Assert.That(tag.Remotes, Is.Empty);
        }
    }

    [TestCase(true, TestName = "Scan_MixedRemoteSuccessAndFailure_FailureFirst_PreservesPositiveMatch_Issue792")]
    [TestCase(false, TestName = "Scan_MixedRemoteSuccessAndFailure_FailureSecond_PreservesPositiveMatch_Issue792")]
    public void Scan_MixedRemoteSuccessAndFailure_PreservesPositiveMatch(bool failureFirst)
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        const string alphaUrl = "https://alpha.example.invalid/repo.git";
        const string omegaUrl = "https://omega.example.invalid/repo.git";
        using (var gitRepository = new Repository(repo.Path))
        {
            gitRepository.Network.Remotes.Add("alpha", alphaUrl);
            gitRepository.Network.Remotes.Add("omega", omegaUrl);
        }

        repo.AddTag("v1.0.0");
        var failingUrl = failureFirst ? alphaUrl : omegaUrl;
        var expectedRemote = failureFirst ? "omega" : "alpha";

        var report = TagInventoryReport.Scan([repo.Path], remoteTagFetcher: FetchTagsAsync);

        var repositoryItem = report.Repositories.Single();
        var tag = repositoryItem.Tags.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repositoryItem.Error, Is.EqualTo("sibling remote failed"));
            Assert.That(tag.Name, Is.EqualTo("v1.0.0"));
            Assert.That(tag.ExistsOnRemote, Is.True);
            Assert.That(tag.Remotes, Is.EqualTo([expectedRemote]));
        }

        return;

        Task<IReadOnlySet<string>> FetchTagsAsync(string url)
        {
            if (string.Equals(url, failingUrl, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("sibling remote failed");
            }

            IReadOnlySet<string> remoteTags = new HashSet<string>(StringComparer.Ordinal) { "v1.0.0" };
            return Task.FromResult(remoteTags);
        }
    }

    [Test]
    public void Scan_FailedRemoteLookup_IsNotCachedAcrossRepositories_Issue792()
    {
        using var scratch = new TempDirectory();
        const string sharedUrl = "https://shared.example.invalid/repo.git";
        var firstPath = CreateTaggedRepositoryWithRemote(Path.Combine(scratch.Path, "repo-a"), sharedUrl);
        var secondPath = CreateTaggedRepositoryWithRemote(Path.Combine(scratch.Path, "repo-b"), sharedUrl);
        var thirdPath = CreateTaggedRepositoryWithRemote(Path.Combine(scratch.Path, "repo-c"), sharedUrl);

        var outcomes = new Queue<Func<IReadOnlySet<string>>>([
            () => throw new InvalidOperationException("transient remote failure"),
            () => new HashSet<string>(StringComparer.Ordinal) { "v1.0.0" }
        ]);

        var report = TagInventoryReport.Scan(
            [firstPath, secondPath, thirdPath],
            remoteTagFetcher: _ => Task.FromResult(outcomes.Dequeue()()));

        Assert.That(report.Repositories, Has.Count.EqualTo(3));
        var firstItem = report.Repositories[0];
        var secondItem = report.Repositories[1];
        var thirdItem = report.Repositories[2];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstItem.Error, Is.EqualTo("transient remote failure"));
            Assert.That(firstItem.Tags.Single().ExistsOnRemote, Is.False);
            Assert.That(firstItem.Tags.Single().Remotes, Is.Empty);
            Assert.That(secondItem.Error, Is.Null);
            Assert.That(secondItem.Tags.Single().ExistsOnRemote, Is.True);
            Assert.That(secondItem.Tags.Single().Remotes, Is.EqualTo(["origin"]));
            Assert.That(thirdItem.Error, Is.Null);
            Assert.That(thirdItem.Tags.Single().ExistsOnRemote, Is.True);
            Assert.That(thirdItem.Tags.Single().Remotes, Is.EqualTo(["origin"]));
        }
    }

    [Test]
    public async Task Scan_RemoteLookupTimeout_ReportsSanitizedErrorWithLocalTag_Issue792()
    {
        using var scratch = new TempDirectory();
        const string remoteUrl = "https://user:fixture-secret@host.example.invalid/repo.git";
        var path = CreateTaggedRepositoryWithRemote(Path.Combine(scratch.Path, "repo"), remoteUrl);
        var pendingLookup = new TaskCompletionSource<(string Output, int ExitCode)>();
        Task<(string Output, int ExitCode)>? gitLookup = null;

        var report = await TagInventoryReport.ScanAsync([path], remoteTagFetcher: url =>
            TagInventoryReport.FetchRemoteTagsAsync(url,
                runGit: (_, lookupToken) => gitLookup = pendingLookup.Task.WaitAsync(lookupToken),
                waitForTimeout: _ => Task.CompletedTask));

        var repository = report.Repositories.Single();
        var tag = repository.Tags.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(gitLookup?.IsCanceled, Is.True);
            Assert.That(repository.Error, Is.EqualTo("git ls-remote timed out for https://host.example.invalid/repo.git"));
            Assert.That(tag.Name, Is.EqualTo("v1.0.0"));
            Assert.That(tag.ExistsOnRemote, Is.False);
            Assert.That(tag.Remotes, Is.Empty);
        }
    }

    [TestCase(true, TestName = "Scan_CancelDuringRemoteLookup_PropagatesCallerCancellation_Issue792")]
    [TestCase(false, TestName = "Scan_CancelDuringUnresponsiveRemoteLookup_CancelsLookupBeforeThrowing_Issue1140")]
    public async Task Scan_CancelDuringRemoteLookup_PropagatesCallerCancellation(bool lookupObservesToken)
    {
        using var scratch = new TempDirectory();
        var path = CreateTaggedRepositoryWithRemote(Path.Combine(scratch.Path, "repo"), "https://host.example.invalid/repo.git");
        using var caller = new CancellationTokenSource();
        var callerToken = caller.Token;
        var pendingLookup = new TaskCompletionSource<(string Output, int ExitCode)>();
        var lookupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var capturedLookupToken = CancellationToken.None;
        var capturedTimeoutToken = CancellationToken.None;
        var callbackInvoked = false;
        CancellationTokenRegistration callbackRegistration = default;
        Task<(string Output, int ExitCode)>? gitLookup = null;

        try
        {
            var scan = TagInventoryReport.ScanAsync([path], cancellationToken: callerToken, remoteTagFetcher: url =>
                TagInventoryReport.FetchRemoteTagsAsync(url, runGit: (_, lookupToken) =>
                {
                    capturedLookupToken = lookupToken;
                    callbackRegistration = lookupToken.Register(() => callbackInvoked = true);
                    gitLookup = lookupObservesToken ? pendingLookup.Task.WaitAsync(lookupToken) : pendingLookup.Task;
                    lookupStarted.SetResult();
                    return gitLookup;
                }, waitForTimeout: timeoutToken =>
                {
                    capturedTimeoutToken = timeoutToken;
                    return CancellationWaits.UntilCancelledAsync(timeoutToken);
                }, cancellationToken: callerToken));
            await lookupStarted.Task;
            await caller.CancelAsync();

            await Assert.ThatAsync(async () => await scan,
                Throws.InstanceOf<OperationCanceledException>()
                    .With.Property(nameof(OperationCanceledException.CancellationToken)).EqualTo(callerToken));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(capturedLookupToken.IsCancellationRequested, Is.True);
                Assert.That(callbackInvoked, Is.True);
                Assert.That(gitLookup?.IsCanceled, Is.EqualTo(lookupObservesToken));
                Assert.That(capturedTimeoutToken.IsCancellationRequested, Is.True);
            }
        }
        finally
        {
            await callbackRegistration.DisposeAsync();
        }
    }

    [Category("Slow")]
    [Test]
    public async Task FetchRemoteTagsAsync_AlreadyCancelled_SignalsCancellationInsteadOfEmptySet()
    {
        using var repo = TempRepoFixture.CreateWithInitialCommit();
        repo.AddOriginRemoteAndPush();
        repo.AddTagAndPush("v1.0.0");
        string originUrl;
        using (var libgitRepo = new Repository(repo.Path))
        {
            originUrl = libgitRepo.Network.Remotes["origin"].Url;
        }

        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var cancellationToken = cancellation.Token;

        Assert.That(
            async () => await TagInventoryReport.FetchRemoteTagsAsync(originUrl, cancellationToken: cancellationToken),
            Throws.InstanceOf<OperationCanceledException>(),
            "The tags a reachable remote has are not reported as absent once the lookup was cancelled.");
    }

    static string CreateTaggedRepositoryWithRemote(string repositoryPath, string remoteUrl)
    {
        using var repository = new Repository(Repository.Init(repositoryPath));
        var signature = new Signature("Test", "test@example.invalid", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
        repository.Commit("initial", signature, signature, new CommitOptions { AllowEmptyCommit = true });
        repository.Network.Remotes.Add("origin", remoteUrl);
        repository.ApplyTag("v1.0.0");
        return repositoryPath;
    }
}

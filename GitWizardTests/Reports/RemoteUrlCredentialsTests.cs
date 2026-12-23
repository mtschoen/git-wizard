using System.Text.Json;
using GitWizard;
using GitWizard.CLI;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

[NonParallelizable]
public class RemoteUrlCredentialsTests
{
    const string RawUrl = "https://user:token@host/x";
    const string DisplayUrl = "https://host/x";

    [TestCase(RawUrl, DisplayUrl, TestName = "Report_StripsRemoteCredentials_Issue642")]
    [TestCase("https::" + RawUrl, "https::" + DisplayUrl, TestName = "Report_StripsRemoteHelperCredentials_Issue642")]
    [TestCase("ssh://git@host:2222/x%20y", "ssh://host:2222/x%20y")]
    [TestCase("git@host:x", "git@host:x")]
    [TestCase("https://host/x@mirror", "https://host/x@mirror")]
    [TestCase("https::https://host/x", "https::https://host/x")]
    [TestCase("https://user:token@host:invalid/x", "[invalid remote URL]")]
    [TestCase("https::https://user:token@host:invalid/x", "[invalid remote URL]")]
    public async Task Report_UsesDisplayRemoteUrl(string configuredUrl, string displayUrl)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using (var git = new Repository(fixture.Path))
        {
            git.Network.Remotes.Add("origin", configuredUrl);
        }

        var repository = new GitWizardRepository(fixture.Path);
        repository.Refresh();
        await using var report = new GitWizardReport();
        report.Repositories.Add(fixture.Path, repository);
        using var text = new StringWriter();
        using var json = new StringWriter();

        ReportTextFormatter.Write(text, report, cached: false);
        Program.WriteReportJson(new RunConfiguration(), report, json);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.RemoteUrls, Is.EqualTo([displayUrl]));
            Assert.That(text.ToString(), Does.Contain("Repositories: 1").And.Not.Contain("user:token"));
            Assert.That(json.ToString(), Does.Contain(displayUrl).And.Not.Contain("user:token"));
        }
    }

    [TestCase("git+ssh://user:secret@host/path", "git+ssh://host/path")]
    [TestCase("a-b.c://user:secret@host/path", "a-b.c://host/path")]
    [TestCase("1a://user:secret@host/path", RemoteUrlDisplay.InvalidRemoteUrl)]
    [TestCase("-a://user:secret@host/path", RemoteUrlDisplay.InvalidRemoteUrl)]
    [TestCase("+a://user:secret@host/path", RemoteUrlDisplay.InvalidRemoteUrl)]
    [TestCase(".a://user:secret@host/path", RemoteUrlDisplay.InvalidRemoteUrl)]
    [TestCase("_a://user:secret@host/path", RemoteUrlDisplay.InvalidRemoteUrl)]
    [TestCase(" https://user:secret@host/path", "https://host/path")]
    [TestCase("ext::-a://user:secret@host/path", RemoteUrlDisplay.InvalidRemoteUrl)]
    [TestCase("-a://user:sec/ret@host/path", RemoteUrlDisplay.InvalidRemoteUrl)]
    public void WithoutUserInfo_NeverShowsPasswordForSchemeShapes(string configuredUrl, string displayUrl)
    {
        var actual = RemoteUrlDisplay.WithoutUserInfo(configuredUrl);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(displayUrl));
            Assert.That(actual, Does.Not.Contain("secret").And.Not.Contain("ret@"));
        }
    }

    [TestCase("git@host:x")]
    [TestCase("git@host:x://y")]
    [TestCase("C:/repos/x")]
    [TestCase("../a://b")]
    [TestCase("https://host/x@mirror")]
    public void WithoutUserInfo_LeavesCredentialFreeRemotesUnchanged(string configuredUrl) =>
        Assert.That(RemoteUrlDisplay.WithoutUserInfo(configuredUrl), Is.EqualTo(configuredUrl));

    [Test]
    public void InMessage_RemovesRawUrlThatFailsClosed()
    {
        const string rawUrl = "-a://user:secret@host/path";
        var displayUrl = RemoteUrlDisplay.WithoutUserInfo(rawUrl);

        var message = RemoteUrlDisplay.InMessage($"Could not fetch {rawUrl}", rawUrl, displayUrl);

        Assert.That(message, Is.EqualTo($"Could not fetch {RemoteUrlDisplay.InvalidRemoteUrl}"));
    }

    [TestCase(RawUrl, DisplayUrl, TestName = "TagInventory_RemoteFailureUsesDisplayUrl_Issue642")]
    [TestCase("https::" + RawUrl, "https::" + DisplayUrl)]
    public void TagInventory_RemoteFailureUsesDisplayUrl(string configuredUrl, string displayUrl)
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddTag("v1");
        using (var git = new Repository(fixture.Path))
        {
            git.Network.Remotes.Add("origin", configuredUrl);
        }

        string? fetchUrl = null;
        var report = TagInventoryReport.Scan([fixture.Path], remoteTagFetcher: url =>
        {
            fetchUrl = url;
            throw new InvalidOperationException($"Could not fetch {url}");
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fetchUrl, Is.EqualTo(configuredUrl));
            Assert.That(report.Repositories.Single().Error, Is.EqualTo($"Could not fetch {displayUrl}"));
            Assert.That(JsonSerializer.Serialize(report), Does.Not.Contain("user:token"));
        }
    }

    [Test]
    public void TagLookup_StartFailureLogsDisplayUrl_Issue642()
    {
        using var emptyPath = new TempDirectory();
        var previousPath = Environment.GetEnvironmentVariable("PATH");
        var previousSink = GitWizardLog.TypedLogMethod;
        var messages = new List<string?>();
        InvalidOperationException? failure;
        try
        {
            Environment.SetEnvironmentVariable("PATH", emptyPath.Path);
            GitWizardLog.TypedLogMethod = (message, _) => messages.Add(message);
            failure = Assert.ThrowsAsync<InvalidOperationException>(
                () => TagInventoryReport.FetchRemoteTagsAsync(RawUrl));
        }
        finally
        {
            GitWizardLog.TypedLogMethod = previousSink;
            Environment.SetEnvironmentVariable("PATH", previousPath);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure?.Message, Does.Contain($"Failed to fetch remote tags for {DisplayUrl}"));
            Assert.That(failure?.Message, Does.Not.Contain("user:token"));
            Assert.That(messages, Has.Some.Contains($"Failed to fetch remote tags for {DisplayUrl}"));
            Assert.That(string.Join('\n', messages), Does.Not.Contain("user:token"));
        }
    }

    [Test]
    public void FetchAll_FailureDoesNotRelayGitStderr_Issue642()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using (var git = new Repository(fixture.Path))
        {
            git.Network.Remotes.Add("origin", RawUrl);
        }

        var previousProtocols = Environment.GetEnvironmentVariable("GIT_ALLOW_PROTOCOL");
        var previousSink = GitWizardLog.TypedLogMethod;
        var messages = new List<string?>();
        try
        {
            Environment.SetEnvironmentVariable("GIT_ALLOW_PROTOCOL", "file");
            GitWizardLog.TypedLogMethod = (message, _) => messages.Add(message);
            Assert.That(GitWizardRepository.FetchAllRemotes(fixture.Path, FetchPrompting.NonInteractive), Is.False);
        }
        finally
        {
            GitWizardLog.TypedLogMethod = previousSink;
            Environment.SetEnvironmentVariable("GIT_ALLOW_PROTOCOL", previousProtocols);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(messages, Has.Some.Contains("git fetch --all failed with exit code"));
            Assert.That(string.Join('\n', messages), Does.Not.Contain("user:token"));
        }
    }

    [TestCase(true, false, null, null)]
    [TestCase(false, false, 17, "git fetch --all failed with exit code 17")]
    [TestCase(false, true, null, "git fetch --all timed out")]
    [TestCase(false, false, null, null)]
    public void FetchAll_UsesRunnerOutcome(bool succeeded, bool timedOut, int? exitCode, string? warning)
    {
        using var directory = new TempDirectory();
        var directoryPath = directory.Path;
        var messages = new List<string?>();
        var previousSink = GitWizardLog.TypedLogMethod;
        GitWizardLog.TypedLogMethod = (message, _) => messages.Add(message);
        try
        {
            var fetched = GitWizardRepository.FetchAllRemotes(directoryPath, FetchPrompting.NonInteractive, (workingDirectory, timeout, arguments) =>
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(workingDirectory, Is.EqualTo(directoryPath));
                    Assert.That(timeout, Is.EqualTo(60_000));
                    string[] expectedArguments = ["fetch", "--all", "--no-recurse-submodules", "-q"];
                    Assert.That(arguments, Is.EqualTo(expectedArguments));
                }

                return new GitCliResult(succeeded, "synthetic process output", TimedOut: timedOut, ExitCode: exitCode);
            });

            using (Assert.EnterMultipleScope())
            {
                Assert.That(fetched, Is.EqualTo(succeeded));
                Assert.That(messages, Has.Count.EqualTo(warning is null ? 0 : 1));
                if (warning is not null)
                {
                    Assert.That(messages, Has.All.EndsWith($"Warning: {warning} for {directoryPath}"));
                }
            }
        }
        finally
        {
            GitWizardLog.TypedLogMethod = previousSink;
        }
    }
}

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>
/// The ls-remote lookup runs through <see cref="GitCli"/>: the injected clock bounds it, a timeout or
/// a cancellation kills git's whole process tree, and credentials stay out of the log.
/// A real git runs an <c>ext::</c> remote whose command blocks until released, so each test observes
/// the surviving or killed child over a loopback connection. NonParallelizable because it sets
/// <c>GIT_ALLOW_PROTOCOL</c> and the log sink.
/// </summary>
[NonParallelizable]
public class RemoteTagLookupLauncherTests
{
    const string WaitForReleaseScript = """
        exec 3<>"/dev/tcp/127.0.0.1/$1" || exit 1
        printf 'ready\n' >&3
        read -r release <&3
        printf 'survived\n' >&3
        """;

    string? _previousProtocols;

    [SetUp]
    public void SetUp()
    {
        _previousProtocols = Environment.GetEnvironmentVariable("GIT_ALLOW_PROTOCOL");
        Environment.SetEnvironmentVariable("GIT_ALLOW_PROTOCOL", "ext");
    }

    [TearDown]
    public void TearDown() => Environment.SetEnvironmentVariable("GIT_ALLOW_PROTOCOL", _previousProtocols);

    [Test]
    public async Task FetchRemoteTagsAsync_WhenGitTimesOut_KillsChildAndThrowsSanitizedTimeout()
    {
        using var scratch = new TempDirectory();
        using var listener = StartListener(out var port);
        var remoteUrl = WriteHangingRemoteUrl(scratch.Path, port);
        var clock = new TimerSignalingClock();
        var cancellationToken = TestContext.CurrentContext.CancellationToken;

        var lookup = TagInventoryReport.FetchRemoteTagsAsync(remoteUrl, clock, cancellationToken);
        using var child = await AcceptRunningChildAsync(listener, lookup, cancellationToken);
        var timeout = await clock.NextTimerAsync(cancellationToken);
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.That(lookup.IsCompleted, Is.False, "The ten second budget is not spent yet.");
        clock.Advance(TimeSpan.FromSeconds(2));

        var failure = Assert.ThrowsAsync<TimeoutException>(async () => await lookup);
        var reply = await ReleaseChildAsync(child, cancellationToken);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout, Is.EqualTo(TimeSpan.FromSeconds(10)));
            Assert.That(failure?.Message, Is.EqualTo($"git ls-remote timed out for {RemoteUrlDisplay.WithoutUserInfo(remoteUrl)}"));
            Assert.That(reply, Is.Null, "Git's child survived the timeout.");
        }
    }

    [Test]
    public async Task Scan_RemoteLookupTimeout_ReportsErrorWithLocalTag()
    {
        using var scratch = new TempDirectory();
        using var listener = StartListener(out var port);
        var remoteUrl = WriteHangingRemoteUrl(scratch.Path, port);
        var path = CreateTaggedRepositoryWithRemote(Path.Combine(scratch.Path, "repo"), remoteUrl);
        var clock = new TimerSignalingClock();
        var cancellationToken = TestContext.CurrentContext.CancellationToken;

        var scan = TagInventoryReport.ScanAsync([path],
            remoteTagFetcher: url => TagInventoryReport.FetchRemoteTagsAsync(url, clock, cancellationToken),
            cancellationToken: cancellationToken);
        using var child = await AcceptRunningChildAsync(listener, scan, cancellationToken);
        await clock.NextTimerAsync(cancellationToken);
        clock.Advance(TimeSpan.FromSeconds(11));

        var report = await scan.WaitAsync(cancellationToken);
        var reply = await ReleaseChildAsync(child, cancellationToken);
        var repository = report.Repositories.Single();
        var tag = repository.Tags.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repository.Error, Does.StartWith("git ls-remote timed out for "));
            Assert.That(tag.Name, Is.EqualTo("v1.0.0"));
            Assert.That(tag.ExistsOnRemote, Is.False);
            Assert.That(tag.Remotes, Is.Empty);
            Assert.That(reply, Is.Null, "Git's child survived the timeout.");
        }
    }

    [Test]
    public async Task Scan_WhenCallerCancels_KillsChildAndPropagatesCancellation()
    {
        using var scratch = new TempDirectory();
        using var listener = StartListener(out var port);
        var remoteUrl = WriteHangingRemoteUrl(scratch.Path, port);
        var path = CreateTaggedRepositoryWithRemote(Path.Combine(scratch.Path, "repo"), remoteUrl);
        using var caller = new CancellationTokenSource();
        var callerToken = caller.Token;
        var testToken = TestContext.CurrentContext.CancellationToken;

        var scan = TagInventoryReport.ScanAsync([path],
            remoteTagFetcher: url => TagInventoryReport.FetchRemoteTagsAsync(url, new TimerSignalingClock(), callerToken),
            cancellationToken: callerToken);
        using var child = await AcceptRunningChildAsync(listener, scan, testToken);
        await caller.CancelAsync();

        await Assert.ThatAsync(async () => await scan,
            Throws.InstanceOf<OperationCanceledException>()
                .With.Property(nameof(OperationCanceledException.CancellationToken)).EqualTo(callerToken));
        var reply = await ReleaseChildAsync(child, testToken);
        Assert.That(reply, Is.Null, "Git's child survived the cancellation.");
    }

    [Test]
    public void FetchRemoteTagsAsync_WhenGitExitsNonZero_ThrowsWithExitCode()
    {
        using var scratch = new TempDirectory();
        var missingRemote = Path.Combine(scratch.Path, "no-such-remote.git");

        var failure = Assert.ThrowsAsync<InvalidOperationException>(
            () => TagInventoryReport.FetchRemoteTagsAsync(missingRemote));

        Assert.That(failure?.Message, Does.StartWith("git ls-remote failed with exit code "));
    }

    [Test]
    public async Task RunDetachedAsync_WhenGitTimesOut_LogsOnlyTheDisplayCommand()
    {
        const string secret = "fixture-secret";
        var clock = new TimerSignalingClock();
        var warnings = new List<string?>();
        var originalSink = GitWizardLog.TypedLogMethod;
        GitWizardLog.TypedLogMethod = (message, type) =>
        {
            if (type == GitWizardLog.LogType.Warning)
            {
                warnings.Add(message);
            }
        };

        try
        {
            using var scratch = new TempDirectory();
            using var listener = StartListener(out var port);
            var scriptPath = WriteScript(scratch.Path);
            var cancellationToken = TestContext.CurrentContext.CancellationToken;

            var running = GitCli.RunDetachedAsync(4_000, clock, "git test-display", CancellationToken.None,
                "-c", $"alias.gw-test-detached=!bash {scriptPath} {port} {secret}", "gw-test-detached");
            using var child = await AcceptRunningChildAsync(listener, running, cancellationToken);
            await clock.NextTimerAsync(cancellationToken);
            clock.Advance(TimeSpan.FromSeconds(5));
            var result = await running.WaitAsync(cancellationToken);
            await ReleaseChildAsync(child, cancellationToken);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(new GitCliResult(false, string.Empty, TimedOut: true)));
                Assert.That(warnings, Has.Some.EndsWith("git test-display timed out"));
                Assert.That(string.Join('\n', warnings), Does.Not.Contain(secret));
            }
        }
        finally
        {
            GitWizardLog.TypedLogMethod = originalSink;
        }
    }

    static TcpListener StartListener(out string port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        return listener;
    }

    static string WriteScript(string directory)
    {
        var scriptPath = Path.Combine(directory, "wait-for-release.sh");
        File.WriteAllText(scriptPath, WaitForReleaseScript.ReplaceLineEndings("\n"));
        return scriptPath.Replace('\\', '/');
    }

    static string WriteHangingRemoteUrl(string directory, string port) =>
        $"ext::bash {WriteScript(directory)} {port}";

    sealed record RunningChild(TcpClient Client, StreamReader Reader) : IDisposable
    {
        public void Dispose()
        {
            Reader.Dispose();
            Client.Dispose();
        }
    }

    static async Task<RunningChild> AcceptRunningChildAsync(TcpListener listener, Task running,
        CancellationToken cancellationToken)
    {
        var accepting = listener.AcceptTcpClientAsync(cancellationToken).AsTask();
        Assert.That(await Task.WhenAny(accepting, running), Is.SameAs(accepting),
            "Git must still be running when its child connects.");
        var client = await accepting;
        var child = new RunningChild(client, new StreamReader(client.GetStream()));
        Assert.That(await child.Reader.ReadLineAsync(cancellationToken), Is.EqualTo("ready"));
        return child;
    }

    // A surviving child replies when released. A killed child closes the connection.
    static async Task<string?> ReleaseChildAsync(RunningChild child, CancellationToken cancellationToken)
    {
        try
        {
            child.Client.Client.Shutdown(SocketShutdown.Send);
            return await child.Reader.ReadLineAsync(cancellationToken);
        }
        catch (SocketException exception) when (exception.SocketErrorCode == SocketError.NotConnected)
        {
            return null;
        }
        catch (IOException exception) when (exception.InnerException is SocketException
        { SocketErrorCode: SocketError.ConnectionReset })
        {
            return null;
        }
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

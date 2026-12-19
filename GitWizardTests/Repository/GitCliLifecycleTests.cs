using System.Globalization;
using System.Net;
using System.Net.Sockets;
using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

[NonParallelizable]
public class GitCliLifecycleTests
{
    [Test]
    public async Task Run_WhenGitTimesOut_KillsItsChildAndWarns_Issue1131()
    {
        using var directory = new TempDirectory();
        using var repository = new Repository(Repository.Init(directory.Path));
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "wait-for-release.sh"), """
            exec 3<>"/dev/tcp/127.0.0.1/$1" || exit 1
            printf 'ready\n' >&3
            read -r release <&3
            printf 'survived\n' >&3
            """.ReplaceLineEndings("\n"));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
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
            var running = GitCli.RunAsync(repository, clock,
                "-c", "alias.gw-test-timeout=!bash wait-for-release.sh", "gw-test-timeout", port);
            var cancellationToken = TestContext.CurrentContext.CancellationToken;
            var accepting = listener.AcceptTcpClientAsync(cancellationToken).AsTask();
            Assert.That(await Task.WhenAny(accepting, running), Is.SameAs(accepting),
                "Git must still be running when its child connects.");
            using var child = await accepting;
            await using var stream = child.GetStream();
            using var reader = new StreamReader(stream);
            var ready = await reader.ReadLineAsync(cancellationToken);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ready, Is.EqualTo("ready"));
                Assert.That(clock.CreatedTimerCount, Is.EqualTo(1), "Git must arm the injected timeout.");
            }

            var timeout = await clock.NextTimerAsync(cancellationToken);
            Assert.That(timeout, Is.EqualTo(TimeSpan.FromMilliseconds(30_000)));
            clock.Advance(TimeSpan.FromSeconds(29));
            Assert.That(running.IsCompleted, Is.False);
            clock.Advance(TimeSpan.FromSeconds(2));
            var result = await running.WaitAsync(cancellationToken);

            // A surviving child replies when released. A killed child closes the connection.
            var reply = await ReleaseChildAsync(child, reader, cancellationToken);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(new GitCliResult(false, string.Empty, TimedOut: true)));
                Assert.That(reply, Is.Null, "Git's child survived the timeout.");
                Assert.That(warnings, Has.Some.EndsWith(" timed out"));
            }
        }
        finally
        {
            GitWizardLog.TypedLogMethod = originalSink;
        }
    }

    static async Task<string?> ReleaseChildAsync(TcpClient child, StreamReader reader, CancellationToken cancellationToken)
    {
        try
        {
            child.Client.Shutdown(SocketShutdown.Send);
            return await reader.ReadLineAsync(cancellationToken);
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

    [Test]
    public void Run_WhenGitCannotStart_ReturnsFailureAndLogsException_Issue1131()
    {
        using var directory = new TempDirectory();
        using var repository = new Repository(Repository.Init(directory.Path));
        var originalPath = Environment.GetEnvironmentVariable("PATH");
        var originalSink = GitWizardLog.TypedLogMethod;
        var errors = new List<string?>();
        try
        {
            Environment.SetEnvironmentVariable("PATH", directory.Path);
            GitWizardLog.TypedLogMethod = (message, _) => errors.Add(message);

            var result = GitCli.Run(repository, "--version");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(new GitCliResult(false, string.Empty)));
                Assert.That(errors, Has.Some.Contains("Exception running git --version"));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
            GitWizardLog.TypedLogMethod = originalSink;
        }
    }

    [Test]
    public void RunIndexRefresh_WithModifiedTrackedFile_DiscardsOutputAndSucceeds_Issue1162()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        using var repository = new Repository(fixture.Path);
        File.WriteAllText(Path.Combine(fixture.Path, "README.md"), "modified content");

        var result = GitCli.RunIndexRefresh(repository);

        Assert.That(result, Is.EqualTo(new GitCliResult(true, string.Empty)));
    }

    [Test]
    public async Task RunQuietInDirectory_WhenDescendantHoldsPipesOpen_SucceedsWithoutKillingDescendant_Issue1133()
    {
        using var directory = new TempDirectory();
        using var repository = new Repository(Repository.Init(directory.Path));
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "wait-for-release.sh"), """
            exec 3<>"/dev/tcp/127.0.0.1/$1" || exit 1
            printf 'ready\n' >&3
            : > "$2"
            read -r release <&3
            printf 'survived\n' >&3
            """.ReplaceLineEndings("\n"));
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "spawn-and-exit.sh"), """
            bash wait-for-release.sh "$1" "$2" &
            while [ ! -f "$2" ]; do :; done
            exit 0
            """.ReplaceLineEndings("\n"));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        var clock = new TimerSignalingClock();
        var cancellationToken = TestContext.CurrentContext.CancellationToken;

        var running = GitCli.RunQuietInDirectoryAsync(directory.Path, 60_000, clock,
            "-c", "alias.gw-test-bg=!bash spawn-and-exit.sh", "gw-test-bg", port, "child-ready");
        using var child = await listener.AcceptTcpClientAsync(cancellationToken);
        await using var stream = child.GetStream();
        using var reader = new StreamReader(stream);
        var ready = await reader.ReadLineAsync(cancellationToken);

        var result = await running.WaitAsync(cancellationToken);
        var reply = await ReleaseChildAsync(child, reader, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ready, Is.EqualTo("ready"));
            Assert.That(result, Is.EqualTo(new GitCliResult(true, string.Empty)));
            Assert.That(reply, Is.EqualTo("survived"), "A surviving descendant must not be killed after a successful exit.");
        }
    }

    [Test]
    public async Task RunQuietInDirectory_WhenGitTimesOut_KillsChildAndReportsTimeout_Issue1133()
    {
        using var directory = new TempDirectory();
        using var repository = new Repository(Repository.Init(directory.Path));
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "wait-for-release.sh"), """
            exec 3<>"/dev/tcp/127.0.0.1/$1" || exit 1
            printf 'ready\n' >&3
            read -r release <&3
            printf 'survived\n' >&3
            """.ReplaceLineEndings("\n"));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        var clock = new TimerSignalingClock();
        var cancellationToken = TestContext.CurrentContext.CancellationToken;

        var running = GitCli.RunQuietInDirectoryAsync(directory.Path, 60_000, clock,
            "-c", "alias.gw-test-timeout=!bash wait-for-release.sh", "gw-test-timeout", port);
        var accepting = listener.AcceptTcpClientAsync(cancellationToken).AsTask();
        Assert.That(await Task.WhenAny(accepting, running), Is.SameAs(accepting),
            "Git must still be running when its child connects.");
        using var child = await accepting;
        await using var stream = child.GetStream();
        using var reader = new StreamReader(stream);
        var ready = await reader.ReadLineAsync(cancellationToken);

        var timeout = await clock.NextTimerAsync(cancellationToken);
        Assert.That(timeout, Is.EqualTo(TimeSpan.FromMilliseconds(60_000)));
        clock.Advance(TimeSpan.FromSeconds(61));
        var result = await running.WaitAsync(cancellationToken);
        var reply = await ReleaseChildAsync(child, reader, cancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ready, Is.EqualTo("ready"));
            Assert.That(result, Is.EqualTo(new GitCliResult(false, string.Empty, TimedOut: true)));
            Assert.That(reply, Is.Null, "Git's child survived the timeout.");
        }
    }

    [Test]
    public void Run_WhenGitExitsNormally_DrainsBothOutputPipes_Issue1131()
    {
        using var directory = new TempDirectory();
        using var repository = new Repository(Repository.Init(directory.Path));
        var line = new string('a', 1024);
        var result = GitCli.Run(repository, "-c",
            "alias.gw-test-output=!emit() { count=0; while test \"$count\" -lt 128; do " +
            "printf '%s\\n' \"$1\"; printf '%s\\n' \"$1\" >&2; count=$((count+1)); done; }; emit",
            "gw-test-output", line);

        var expected = string.Concat(Enumerable.Repeat(line + "\n", 128));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Succeeded, Is.True);
            Assert.That(result.Output, Has.Length.EqualTo(expected.Length));
            Assert.That(result.Output.Equals(expected, StringComparison.Ordinal), Is.True,
                "The returned stdout must contain every line in order.");
        }
    }
}

using System.Text.Json;
using GitWizard;

namespace GitWizardTests;

public class FetchSessionTests
{
    static readonly string CommonDirectory = Path.Combine("repository", ".git");

    [Test]
    public void Fetch_SharedGitDirectory_RunsGitOnceAndSharesTheFailure()
    {
        var runs = 0;
        var session = new FetchSession(FetchPrompting.Interactive, (_, _, _) =>
        {
            runs++;
            return new GitCliResult(false, string.Empty, ExitCode: 128);
        });

        var first = session.Fetch("checkout", CommonDirectory).Failure;
        var second = session.Fetch("linked-worktree", CommonDirectory).Failure;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runs, Is.EqualTo(1));
            Assert.That(first, Is.EqualTo("Fetch failed: git fetch --all exited with code 128"));
            Assert.That(second, Is.EqualTo(first));
        }
    }

    [TestCase(true, "Fetch failed: git fetch --all timed out")]
    [TestCase(false, "Fetch failed: git fetch --all could not be run")]
    public void Fetch_WithoutAnExitCode_SaysWhatHappened(bool timedOut, string expected)
    {
        var session = new FetchSession(FetchPrompting.Interactive, (_, _, _) => new GitCliResult(false, string.Empty, TimedOut: timedOut));

        Assert.That(session.Fetch("checkout", CommonDirectory).Failure, Is.EqualTo(expected));
    }

    [Test]
    public void Fetch_WhenTheRemotesCannotSayWhatWasDeleted_IsAFailure()
    {
        var session = new FetchSession(FetchPrompting.Interactive,
            (_, _, _) => new GitCliResult(true, string.Empty), _ => null);

        var outcome = session.Fetch("checkout", CommonDirectory);

        Assert.That(outcome.Failure,
            Is.EqualTo("Fetch failed: could not ask the remotes which branches were deleted"));
    }

    [TestCase(null, false)]
    [TestCase("Fetch failed: git fetch --all timed out", false)]
    [TestCase("Fetch failed: git fetch --all timed out; object not found", true)]
    [TestCase("object not found", true)]
    public void HasStatusError_ForASavedEntry_IgnoresALoneFetchFailure(string? refreshError, bool expected)
    {
        var saved = JsonSerializer.Serialize(new GitWizardRepository("saved") { RefreshError = refreshError });

        var loaded = JsonSerializer.Deserialize<GitWizardRepository>(saved)!;

        Assert.That(loaded.HasStatusError, Is.EqualTo(expected));
    }
}

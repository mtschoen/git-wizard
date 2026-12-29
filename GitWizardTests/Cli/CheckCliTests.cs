using GitWizard;
using GitWizard.CLI;
using GitWizardTests.TestSupport;
using static GitWizardTests.TestSupport.CliTestInvocation;

namespace GitWizardTests;

/// <summary>`git-wizard check` end to end against local bare remotes (git-wizard#1227).</summary>
// Shares the CLI entry point's log state.
[NonParallelizable]
[Category("Slow")]
public class CheckCliTests
{
    LocalFilesSandbox? _sandbox;

    [SetUp]
    public void SetUp() => _sandbox = new LocalFilesSandbox();

    [TearDown]
    public void TearDown()
    {
        _sandbox?.Dispose();
        _sandbox = null;
    }

    static async Task<(int ExitCode, string Output)> CheckAsync(string path, params string[] extraArguments)
    {
        var result = await RunCliInProcessAsync(["check", path, .. extraArguments]);
        return (result.ExitCode, result.StandardOutput);
    }

    static void AssertAnswer((int ExitCode, string Output) answer, string path, string verdict)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(answer.ExitCode, Is.EqualTo(verdict == "ready" ? 0 : 1), answer.Output);
            Assert.That(answer.Output, Does.StartWith($"{path}: {verdict}{Environment.NewLine}"));
        }
    }

    [Test]
    public async Task Check_DetachedSubmoduleBehindAStaleTrackingRef_IsNotReadyAndNamesIt()
    {
        using var scenario = FetchScenario.Create();
        scenario.PinSubmoduleToRemoteTip();
        scenario.Advance("lib");
        scenario.Advance("lib");
        scenario.Advance("lib");

        var answer = await CheckAsync(scenario.Superproject);

        AssertAnswer(answer, scenario.Superproject, "not ready");
        Assert.That(answer.Output, Does.Contain($"{scenario.Superproject}: submodule lib: StaleUpstream")
            .And.Contain("behind upstream by 3 commit(s)"));
    }

    [Test]
    public async Task Check_CurrentSuperprojectWithADetachedSubmodule_IsReady()
    {
        using var scenario = FetchScenario.Create();
        scenario.PinSubmoduleToRemoteTip();

        var answer = await CheckAsync(scenario.Superproject);

        AssertAnswer(answer, scenario.Superproject, "ready");
    }

    [Test]
    public async Task Check_LeavesTheCachedReportAlone()
    {
        using var scenario = FetchScenario.Create();

        await CheckAsync(scenario.Superproject);

        Assert.That(File.Exists(GitWizardReport.GetCachedReportPath()), Is.False);
    }

    [TestCase("super", "Fetch failed: ")]
    [TestCase("lib", "submodule lib: unknown (refresh failed: Fetch failed: ")]
    public async Task Check_UnreachableRemote_IsUnknown(string remoteName, string reason)
    {
        using var scenario = FetchScenario.Create();
        scenario.RemoveRemote(remoteName);

        var answer = await CheckAsync(scenario.Superproject);

        AssertAnswer(answer, scenario.Superproject, "unknown");
        Assert.That(answer.Output, Does.Contain(reason));
    }

    [Test]
    public async Task Check_UnresolvableDefaultBranch_IsUnknown()
    {
        using var work = GitScenarioRepo.Create();
        using var origin = new TempDirectory("gw-check-origin-");
        TempRepoFixture.RunGit(origin.Path, "init", "-q", "--bare", "-b", "main");
        work.Git("remote", "add", "origin", origin.Path);
        work.Git("push", "-q", "-u", "origin", "main:trunk");

        var answer = await CheckAsync(work.Path);

        AssertAnswer(answer, work.Path, "unknown");
        Assert.That(answer.Output, Does.Contain("the remote default branch cannot be resolved"));
    }

    [Test]
    public async Task Check_PathThatIsNotARepository_IsUnknown()
    {
        using var directory = new TempDirectory("gw-check-plain-");
        var missing = Path.Combine(directory.Path, "missing");

        var plain = await CheckAsync(directory.Path);
        var absent = await CheckAsync(missing);

        AssertAnswer(plain, directory.Path, "unknown");
        AssertAnswer(absent, missing, "unknown");
    }

    [Test]
    public async Task Check_PlainCheckoutCurrentAndClean_IsReady()
    {
        using var work = GitScenarioRepo.Create();
        work.AddOrigin();

        AssertAnswer(await CheckAsync(work.Path), work.Path, "ready");
    }

    [Test]
    public async Task Check_DeclaredSubmodulePathThatIsRefused_IsUnknownAndNamesTheReason()
    {
        using var work = GitScenarioRepo.Create();
        work.Commit(".gitmodules", "[submodule \"outside\"]\n\tpath = ../outside\n\turl = ../outside.git\n", "declare");
        work.AddOrigin();

        var answer = await CheckAsync(work.Path);

        AssertAnswer(answer, work.Path, "unknown");
        Assert.That(answer.Output, Does.Contain("submodule ../outside: unknown (The path is not below its parent repository"));
    }

    [Test]
    public async Task Check_PlainCheckoutBehindAStaleTrackingRef_IsNotReady()
    {
        using var work = GitScenarioRepo.Create();
        work.AddOrigin();
        work.Commit("new.txt", "new", "on the remote");
        work.Git("push", "-q", "origin", "main");
        work.Git("reset", "-q", "--hard", "HEAD~1");
        work.Git("update-ref", "refs/remotes/origin/main", "HEAD");

        var answer = await CheckAsync(work.Path);

        AssertAnswer(answer, work.Path, "not ready");
        Assert.That(answer.Output, Does.Contain("behind its upstream by 1"));
    }

    [Test]
    public async Task Check_PlainCheckoutDirtyAndUnpushed_NamesBoth()
    {
        using var work = GitScenarioRepo.Create();
        work.AddOrigin();
        work.Commit("new.txt", "new", "never pushed");
        work.Write("base.txt", "edited");

        var answer = await CheckAsync(work.Path);

        AssertAnswer(answer, work.Path, "not ready");
        Assert.That(answer.Output, Does.Contain($"{work.Path}: uncommitted changes")
            .And.Contain($"{work.Path}: HEAD is not on any remote-tracking branch"));
    }

    [Test]
    public async Task Check_LinkedWorktreeDetachedAtTheRemoteTip_IgnoresADirtyMainCheckout()
    {
        using var work = GitScenarioRepo.Create();
        work.AddOrigin();
        using var linked = new TempDirectory("gw-check-wt-", create: false);
        work.Git("worktree", "add", "-q", "--detach", linked.Path);
        work.Write("base.txt", "edited");

        AssertAnswer(await CheckAsync(linked.Path), linked.Path, "ready");
    }

    [Test]
    public async Task Check_Silent_PrintsNothingAndKeepsTheExitCode()
    {
        using var work = GitScenarioRepo.Create();

        var (exitCode, output) = await CheckAsync(work.Path, "--silent");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output, Is.Empty);
        }
    }

    [TestCase("check")]
    [TestCase("check", "one", "two")]
    [TestCase("--fetch", "check", "one")]
    [TestCase("--json", "check", "one")]
    public void Check_UnusableArguments_AreAParseError(params string[] arguments)
    {
        using var writer = new StringWriter();

        Assert.That(CliParser.Parse(arguments, writer, writer).HasParseError, Is.True);
    }

    [Test]
    public void Check_Help_PrintsUsage()
    {
        using var writer = new StringWriter();

        var result = CliParser.Parse(["check", "--help"], writer, writer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Command, Is.EqualTo(CommandKind.HelpPrinted));
            Assert.That(writer.ToString(), Does.Contain("Usage: git-wizard check"));
        }
    }
}

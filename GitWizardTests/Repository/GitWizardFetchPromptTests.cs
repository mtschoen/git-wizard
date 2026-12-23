using GitWizard;
using GitWizard.CLI;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

/// <summary>
/// The command line's fetch can never wait on a prompt; the desktop's fetch is left as the user
/// configured it. A stand-in named <c>ssh</c>, configured as the checkout's <c>core.sshCommand</c>,
/// records what the fetch process handed it and then refuses the connection.
/// </summary>
// Clears process-wide variables: the ssh ones outrank core.sshCommand, and an inherited
// non-interactive setting would pass the assertions without the code under test.
[NonParallelizable]
[Category("Slow")]
public class GitWizardFetchPromptTests
{
    static readonly string[] ClearedVariables =
    [
        "GIT_SSH_COMMAND", "GIT_SSH", "GIT_TERMINAL_PROMPT", "GCM_INTERACTIVE", "GIT_ASKPASS", "SSH_ASKPASS",
        "SSH_ASKPASS_REQUIRE"
    ];

    static readonly string[] Untouched =
    [
        "GIT_TERMINAL_PROMPT=unset", "GCM_INTERACTIVE=unset", "GIT_ASKPASS=unset", "SSH_ASKPASS=unset",
        "SSH_ASKPASS_REQUIRE=unset"
    ];

    Dictionary<string, string?> _originalVariables = [];
    LocalFilesSandbox? _sandbox;
    TempRepoFixture? _repository;
    TempDirectory? _directory;

    string RecordPath => Path.Combine(_directory!.Path, "record.txt");

    [SetUp]
    public void SetUp()
    {
        _originalVariables = ClearedVariables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        foreach (var name in ClearedVariables)
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        _sandbox = new LocalFilesSandbox();
        _repository = TempRepoFixture.CreateWithInitialCommit();
        _directory = new TempDirectory("gw-prompt-");
        ConfigureStandInSsh();
    }

    [TearDown]
    public void TearDown()
    {
        _directory?.Dispose();
        _repository?.Dispose();
        _sandbox?.Dispose();
        foreach (var (name, value) in _originalVariables)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    void ConfigureStandInSsh()
    {
        var standIn = Path.Combine(_directory!.Path, "ssh");
        File.WriteAllText(standIn, string.Join('\n',
            "#!/bin/sh",
            "{",
            "echo \"arguments=$*\"",
            "echo \"GIT_TERMINAL_PROMPT=${GIT_TERMINAL_PROMPT-unset}\"",
            "echo \"GCM_INTERACTIVE=${GCM_INTERACTIVE-unset}\"",
            "echo \"GIT_ASKPASS=${GIT_ASKPASS-unset}\"",
            "echo \"SSH_ASKPASS=${SSH_ASKPASS-unset}\"",
            "echo \"SSH_ASKPASS_REQUIRE=${SSH_ASKPASS_REQUIRE-unset}\"",
            $"}} > '{RecordPath.Replace('\\', '/')}'",
            "exit 255",
            string.Empty));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(standIn, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var path = _repository!.Path;
        TempRepoFixture.RunGit(path, "config", "core.sshCommand", $"'{standIn.Replace('\\', '/')}' -v");
        TempRepoFixture.RunGit(path, "remote", "add", "origin", "ssh://git@host.invalid/repository.git");
    }

    async Task RunCommandLineAsync(params string[] extraArguments)
    {
        var runConfiguration = CliParser.Parse(
            ["--no-mft", "--no-local-commit-count", "--paths", _repository!.Path, "--fetch", .. extraArguments]);
        var configuration = new GitWizardConfiguration { IncludeTempDirectories = true };
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        await Program.RunCommandCoreAsync(runConfiguration, configuration, stdout: stdout, stderr: stderr);
    }

    void AssertNonInteractive(params string[] askPassLines)
    {
        var recorded = File.ReadAllLines(RecordPath);
        string[] expected =
        [
            "GIT_TERMINAL_PROMPT=0", "GCM_INTERACTIVE=never", askPassLines[0], askPassLines[1],
            "SSH_ASKPASS_REQUIRE=unset"
        ];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorded[0], Does.StartWith("arguments=-v -o BatchMode=yes "));
            Assert.That(recorded.Skip(1).ToArray(), Is.EqualTo(expected));
        }
    }

    void AssertUntouched()
    {
        var recorded = File.ReadAllLines(RecordPath);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorded[0], Does.StartWith("arguments=-v ").And.Not.Contain("BatchMode"));
            Assert.That(recorded.Skip(1).ToArray(), Is.EqualTo(Untouched));
        }
    }

    [Test]
    public async Task CommandLineReport_FetchesNonInteractively()
    {
        await RunCommandLineAsync();

        AssertNonInteractive("GIT_ASKPASS=unset", "SSH_ASKPASS=unset");
    }

    [Test]
    public async Task CommandLineMerge_FetchesNonInteractively()
    {
        await RunCommandLineAsync("--merge", "--save-path", Path.Combine(_directory!.Path, "merged.json"));

        AssertNonInteractive("GIT_ASKPASS=unset", "SSH_ASKPASS=unset");
    }

    // A token handed over by an askpass program is a source nothing has to answer.
    [Test]
    public async Task CommandLineReport_LeavesTheUsersAskPassProgramsInPlace()
    {
        Environment.SetEnvironmentVariable("GIT_ASKPASS", "users-git-askpass");
        Environment.SetEnvironmentVariable("SSH_ASKPASS", "users-ssh-askpass");

        await RunCommandLineAsync();

        AssertNonInteractive("GIT_ASKPASS=users-git-askpass", "SSH_ASKPASS=users-ssh-askpass");
    }

    [Test]
    public void DesktopFetchAndRefresh_AsksForInteractiveFetches()
    {
        var options = TestViewModels.Create().Refresh.CreateReportOptions(fetchRemotes: true, rebuild: false);

        Assert.That(options.FetchPrompting, Is.EqualTo(FetchPrompting.Interactive));
    }

    // The desktop's per-repository button.
    [Test]
    public void DesktopRepositoryRefresh_LeavesTheFetchEnvironmentUnchanged()
    {
        var surveyed = new GitWizardRepository(_repository!.Path);

        surveyed.Refresh(fetchRemotes: true);

        AssertUntouched();
        Assert.That(surveyed.RefreshError, Does.StartWith("Fetch failed: git fetch --all exited with code "));
    }

    // The desktop's Fetch and Refresh, which goes through the report.
    [Test]
    public void DesktopReportRefresh_LeavesTheFetchEnvironmentUnchanged()
    {
        var report = new GitWizardReport(new GitWizardConfiguration());

        report.Refresh([_repository!.Path], fetchRemotes: true);

        AssertUntouched();
    }
}

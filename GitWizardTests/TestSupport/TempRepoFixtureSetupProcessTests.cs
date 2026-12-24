namespace GitWizardTests.TestSupport;

/// <summary>
/// Setup children of <see cref="TempRepoFixture"/> run with nobody to answer a prompt, and a failing
/// one reports everything it printed. Each probe is a git shell alias, so it runs on every platform.
/// </summary>
// Sets process-wide variables to hostile values, so an inherited non-interactive setting cannot
// pass the assertions without the fixture's own.
[TestFixture, NonParallelizable]
sealed class TempRepoFixtureSetupProcessTests
{
    static readonly (string Name, string? Value)[] HostileVariables =
    [
        ("GIT_TERMINAL_PROMPT", "1"),
        ("GCM_INTERACTIVE", "always"),
        ("GIT_ASKPASS", "hostile-askpass"),
        ("SSH_ASKPASS_REQUIRE", "force"),
        ("GIT_EDITOR", "hostile-editor"),
        ("GIT_SEQUENCE_EDITOR", "hostile-editor"),
        ("GIT_SSH_COMMAND", null),
        ("GIT_SSH", null),
    ];

    readonly Dictionary<string, string?> _savedValues = [];
    TempDirectory _directory = null!;

    string ProbePath => Path.Combine(_directory.Path, "probe.txt");

    [SetUp]
    public void SetUp()
    {
        foreach (var (name, value) in HostileVariables)
        {
            _savedValues[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        _directory = new TempDirectory("gw-setup-process-");
    }

    [TearDown]
    public void TearDown()
    {
        _directory.Dispose();
        foreach (var (name, value) in _savedValues)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    void Probe(string shellScript) =>
        TempRepoFixture.RunGit(_directory.Path, "-c", $"alias.probe=!{shellScript}", "probe");

    [TestCase("GIT_TERMINAL_PROMPT", "0")]
    [TestCase("GCM_INTERACTIVE", "never")]
    [TestCase("GIT_ASKPASS", "")]
    [TestCase("SSH_ASKPASS_REQUIRE", "never")]
    [TestCase("GIT_EDITOR", "true")]
    [TestCase("GIT_SEQUENCE_EDITOR", "true")]
    [TestCase("GIT_SSH_COMMAND", "ssh -o BatchMode=yes")]
    public void SetupChild_CannotPrompt(string name, string expected)
    {
        Probe("env > probe.txt");

        Assert.That(File.ReadAllLines(ProbePath), Does.Contain($"{name}={expected}"));
    }

    [Test]
    public void SetupChild_ReadsEndOfFileFromStandardInput()
    {
        Probe("cat > probe.txt");

        Assert.That(File.ReadAllText(ProbePath), Is.Empty);
    }

    [Test]
    public void FailingSetupChild_ReportsBothStreams()
    {
        // The markers are assembled by printf, so the command line echoed in the message cannot match them.
        var exception = Assert.Throws<InvalidOperationException>(
            () => Probe("printf 'out:%s\\n' alpha; printf 'err:%s\\n' beta >&2; exit 3"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.Message, Does.Contain("(exit 3)"));
            Assert.That(exception.Message, Does.Contain("out:alpha"));
            Assert.That(exception.Message, Does.Contain("err:beta"));
        }
    }
}

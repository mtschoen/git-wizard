using GitWizard;
using GitWizard.CLI;

namespace GitWizardTests;

/// <summary>
/// Checks where shared root options may sit relative to the <c>tags</c>, <c>branches</c> and <c>prune</c>
/// subcommands: before or after the subcommand, in both positions, and rejected when the subcommand lacks them.
/// </summary>
[NonParallelizable]
sealed class RunConfigurationRootOptionPositionTests
{
    bool _originalVerboseMode;
    bool _originalSilentMode;
    Action<string?> _originalLogMethod = null!;

    [SetUp]
    public void SetUp()
    {
        _originalVerboseMode = GitWizardLog.VerboseMode;
        _originalSilentMode = GitWizardLog.SilentMode;
        _originalLogMethod = GitWizardLog.LogMethod;
    }

    [TearDown]
    public void TearDown()
    {
        GitWizardLog.VerboseMode = _originalVerboseMode;
        GitWizardLog.SilentMode = _originalSilentMode;
        GitWizardLog.LogMethod = _originalLogMethod;
    }

    static readonly string[] Subcommands = ["tags", "branches", "prune"];

    static readonly string ExistingConfigFile = typeof(RunConfigurationRootOptionPositionTests).Assembly.Location;

    static readonly string SavePathInExistingDirectory = Path.Combine(AppContext.BaseDirectory, "report.json");

    static IEnumerable<TestCaseData> SharedRootOptionCases()
    {
        (string[] Tokens, string Name)[] sharedOptions =
        [
            (["--paths", "a,b"], "--paths"), (["-p", "a,b"], "-p"),
            (["--filter", "needle"], "--filter"), (["-f", "needle"], "-f"),
            (["--save-path", SavePathInExistingDirectory], "--save-path"),
            (["--config-path", ExistingConfigFile], "--config-path"),
            (["--minified"], "--minified"),
            (["--no-mft"], "--no-mft"),
            (["--verbose"], "--verbose"), (["-v"], "-v"),
            (["--silent"], "--silent"), (["-s"], "-s")
        ];
        foreach (var subcommand in Subcommands)
        {
            foreach (var (tokens, name) in sharedOptions)
            {
                yield return new TestCaseData(subcommand, tokens).SetName($"SharedRootOption_{name}_{subcommand}");
            }
        }
    }

    static IEnumerable<TestCaseData> RejectedRootOptionCases()
    {
        string[] flags =
        [
            "--rebuild-report", "--no-refresh", "--rebuild-repo-list", "--rebuild-all", "--setup-defender",
            "--scan-only", "--no-local-commit-count", "--no-worktrees", "--json", "--sweep", "--merge", "--clear-cache",
            "--clear-index-cache", "--index-cache-status", "--delete-all-local-files", "--db-size",
            "--all-branches", "--watch"
        ];
        foreach (var subcommand in Subcommands)
        {
            foreach (var option in flags)
            {
                yield return new TestCaseData(new[] { option, subcommand }, subcommand, option).SetName($"RootOption_{option}_Before_{subcommand}");
            }
        }
    }

    [TestCaseSource(nameof(SharedRootOptionCases))]
    public void Parse_SharedRootOptionBeforeSubcommand_EqualsTheOptionAfterIt(string subcommand, string[] optionTokens)
    {
        var before = CliParser.Parse([.. optionTokens, subcommand]);
        var after = CliParser.Parse([subcommand, .. optionTokens]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.HasParseError, Is.False);
            Assert.That(before, Is.EqualTo(after));
        }
    }

    [TestCase("tags")]
    [TestCase("branches")]
    [TestCase("prune")]
    public void Parse_FlagInBothPositions_IsOn(string subcommand)
    {
        var parsed = CliParser.Parse(["--no-mft", subcommand, "--no-mft"]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.HasParseError, Is.False);
            Assert.That(parsed.NoMft, Is.True);
        }
    }

    [TestCase("tags")]
    [TestCase("branches")]
    [TestCase("prune")]
    public void Parse_ValueOptionInBothPositions_TheValueAfterTheSubcommandWins(string subcommand)
    {
        var parsed = CliParser.Parse(["--filter", "first", subcommand, "--filter", "second"]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.HasParseError, Is.False);
            Assert.That(parsed.FilterPattern, Is.EqualTo("second"));
        }
    }

    [TestCase("tags")]
    [TestCase("branches")]
    [TestCase("prune")]
    public void Parse_InvalidSavePathBeforeSubcommand_ReportsParseError(string subcommand)
    {
        var parsed = CliParser.Parse(["--save-path", "/no/such/dir/out.json", subcommand]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.HasParseError, Is.True);
            Assert.That(parsed.SavePath, Is.Null);
        }
    }

    [TestCase("tags")]
    [TestCase("branches")]
    [TestCase("prune")]
    public void Parse_MissingConfigPathBeforeSubcommand_ReportsParseError(string subcommand)
    {
        var parsed = CliParser.Parse(["--config-path", "/no/such/config.json", subcommand]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.HasParseError, Is.True);
            Assert.That(parsed.CustomConfigurationPath, Is.Null);
        }
    }

    [Test]
    public void Parse_VerboseBeforeSubcommand_SetsTheVerboseLogMode()
    {
        CliParser.Parse(["--verbose", "tags"]);
        Assert.That(GitWizardLog.VerboseMode, Is.True);
    }

    [Test]
    public void Parse_SilentBeforeSubcommand_SetsTheSilentLogMode()
    {
        GitWizardLog.SilentMode = false;
        CliParser.Parse(["--silent", "tags"]);
        Assert.That(GitWizardLog.SilentMode, Is.True);
    }

    [TestCaseSource(nameof(RejectedRootOptionCases))]
    public void Parse_RootOptionTheSubcommandLacks_ReportsParseErrorNamingOptionAndSubcommand(string[] arguments, string subcommand, string option)
    {
        var messages = new List<string?>();
        var originalTyped = GitWizardLog.TypedLogMethod;
        GitWizardLog.TypedLogMethod = (message, _) => messages.Add(message);
        try
        {
            var parsed = CliParser.Parse(arguments);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(parsed.HasParseError, Is.True);
                Assert.That(messages, Has.Some.Contains($"'{subcommand}'"));
                Assert.That(messages, Has.Some.Contains(option));
            }
        }
        finally
        {
            GitWizardLog.TypedLogMethod = originalTyped;
        }
    }

    [Test]
    public void Parse_SubcommandOptionAfterSubcommand_IsStillAccepted()
    {
        var parsed = CliParser.Parse(["tags", "--no-mft"]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.HasParseError, Is.False);
            Assert.That(parsed.NoMft, Is.True);
        }
    }
}

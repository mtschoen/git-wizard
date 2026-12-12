using GitWizard;
using GitWizard.CLI;

namespace GitWizardTests;

[TestFixture]
[NonParallelizable]
public class TagsAndBranchesCliTests
{
    bool _originalVerboseMode;

    [SetUp]
    public void SetUp()
    {
        _originalVerboseMode = GitWizardLog.VerboseMode;
    }

    [TearDown]
    public void TearDown()
    {
        GitWizardLog.VerboseMode = _originalVerboseMode;
        GitWizardLog.SilentMode = true;
    }

    [Test]
    public void Parse_TagsCommand_SetsDefaults()
    {
        var result = CliParser.Parse(["tags"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Command, Is.EqualTo(CommandKind.Tags));
            Assert.That(result.TagMatchPattern, Is.EqualTo("*"));
            Assert.That(result.HasParseError, Is.False);
            Assert.That(result.Command, Is.Not.EqualTo(CommandKind.HelpPrinted));
        }
    }

    [TestCase("-m", "archive/*")]
    [TestCase("--match", "v1.*")]
    public void Parse_TagsCommand_MatchOptionSetsPattern(string matchOption, string pattern)
    {
        var result = CliParser.Parse(["tags", matchOption, pattern]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Command, Is.EqualTo(CommandKind.Tags));
            Assert.That(result.TagMatchPattern, Is.EqualTo(pattern));
            Assert.That(result.HasParseError, Is.False);
        }
    }

    [Test]
    public void Parse_TagsCommand_WithStandardOptions()
    {
        var result = CliParser.Parse(["tags", "-p", "/repo/one,/repo/two", "-f", "repo", "--minified", "--no-mft", "-v"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasParseError, Is.False);
            Assert.That(result.Command, Is.EqualTo(CommandKind.Tags));
            Assert.That(result.PathsArgument, Is.EqualTo("/repo/one,/repo/two"));
            Assert.That(result.FilterPattern, Is.EqualTo("repo"));
            Assert.That(result.Minified, Is.True);
            Assert.That(result.NoMft, Is.True);
            Assert.That(GitWizardLog.VerboseMode, Is.True);
        }
    }

    [TestCase("tags", "--help", "Glob pattern to match tag names")]
    [TestCase("branches", "-h", "Requires a branch;", TestName = "Parse_BranchesHelp_DescribesRequiredBranch_Issue785")]
    public void Parse_HelpOption_DescribesCommandOption(string command, string helpOption, string optionDescription)
    {
        using var output = new StringWriter();
        var original = Console.Out;
        try
        {
            Console.SetOut(output);
            Assert.That(CliParser.Parse([command, helpOption]).Command, Is.EqualTo(CommandKind.HelpPrinted));
        }
        finally
        {
            Console.SetOut(original);
        }

        Assert.That(output.ToString(), Does.Contain(optionDescription));
    }

    [Test]
    public void Parse_BranchesCommand_SetsDefaults()
    {
        var result = CliParser.Parse(["branches"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Command, Is.EqualTo(CommandKind.Branches));
            Assert.That(result.NotMergedOnly, Is.False);
            Assert.That(result.NotMergedBranch, Is.Null);
            Assert.That(result.HasParseError, Is.False);
            Assert.That(result.Command, Is.Not.EqualTo(CommandKind.HelpPrinted));
        }
    }

    [Test]
    public void Parse_BranchesCommand_NotMergedOptionSetsBranch()
    {
        const string branch = "main";
        var result = CliParser.Parse(["branches", "--not-merged", branch]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Command, Is.EqualTo(CommandKind.Branches));
            Assert.That(result.NotMergedOnly, Is.True);
            Assert.That(result.NotMergedBranch, Is.EqualTo(branch));
            Assert.That(result.HasParseError, Is.False);
        }
    }

    [TestCase("-paths", "/repo")]
    [TestCase("-save-path", "report.json")]
    [TestCase("-silent")]
    [TestCase("--print-minified")]
    [TestCase("--sweep", "--print-minified")]
    [TestCase("tags", "--print-minified")]
    [TestCase("branches", "--print-minified")]
    [TestCase("prune", "--print-minified")]
    [TestCase("branches", "--not", "main")]
    public void Parse_RemovedAliasSpelling_FailsLikeAnUnknownOption(params string[] arguments)
    {
        var result = CliParser.Parse(arguments);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(CliParser.Parse(["--unknown-option"])));
            Assert.That(result.HasParseError, Is.True);
        }
    }

    [Test]
    public void Parse_BranchesCommand_WithStandardOptions()
    {
        var result = CliParser.Parse(["branches", "-p", "/path/a", "-f", "alpha", "--minified", "--no-mft"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasParseError, Is.False);
            Assert.That(result.Command, Is.EqualTo(CommandKind.Branches));
            Assert.That(result.PathsArgument, Is.EqualTo("/path/a"));
            Assert.That(result.FilterPattern, Is.EqualTo("alpha"));
            Assert.That(result.Minified, Is.True);
            Assert.That(result.NoMft, Is.True);
        }
    }
}

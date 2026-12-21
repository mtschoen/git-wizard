using System.Text.RegularExpressions;
using GitWizard;
using GitWizard.CLI;

namespace GitWizardTests;

[TestFixture]
[NonParallelizable]
public class RemotesAndContainsCliTests
{
    [TearDown]
    public void TearDown()
    {
        GitWizardLog.VerboseMode = false;
        GitWizardLog.SilentMode = true;
    }

    [Test]
    public void Parse_RemotesDefaultsAndOptions()
    {
        var defaults = CliParser.Parse(["remotes"]);
        var regex = CliParser.Parse(["remotes", "-m", "team", "--regex", "--minified"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(defaults.Command, Is.EqualTo(CommandKind.Remotes));
            Assert.That(defaults.RemoteMatchPattern, Is.EqualTo("*"));
            Assert.That(defaults.RemoteMatchRegex, Is.False);
            Assert.That(regex.RemoteMatchPattern, Is.EqualTo("team"));
            Assert.That(regex.RemoteMatchRegex, Is.True);
            Assert.That(regex.Minified, Is.True);
        }
    }

    [Test]
    public void Parse_RemotesRegexWithoutMatchDefaultsToMatchAll()
    {
        var parsed = CliParser.Parse(["remotes", "--regex"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.HasParseError, Is.False);
            Assert.That(parsed.Command, Is.EqualTo(CommandKind.Remotes));
            Assert.That(parsed.RemoteMatchPattern, Is.EqualTo(".*"));
            Assert.That(parsed.RemoteMatchRegex, Is.True);
        }
    }

    [Test]
    public void Parse_RemotesInvalidRegexReportsParseError()
    {
        using var error = new StringWriter();

        var parsed = CliParser.Parse(["remotes", "--match", "[invalid", "--regex"], stderr: error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.HasParseError, Is.True);
            Assert.That(error.ToString(), Does.Contain("Invalid --match regular expression"));
        }
    }

    [Test]
    public void Parse_ContainsRequiresAtLeastOneRevision()
    {
        var missing = CliParser.Parse(["contains"]);
        var parsed = CliParser.Parse(["contains", "main", "0123456789012345678901234567890123456789"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(missing.HasParseError, Is.True);
            Assert.That(parsed.Command, Is.EqualTo(CommandKind.Contains));
            Assert.That(parsed.ContainsRevisions, Is.EqualTo(["main", "0123456789012345678901234567890123456789"]));
        }
    }

    [TestCase("remotes", "Usage: git-wizard remotes")]
    [TestCase("contains", "Usage: git-wizard contains")]
    public void Parse_HelpDescribesVerb(string command, string expected)
    {
        using var output = new StringWriter();

        var result = CliParser.Parse([command, "--help"], output);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Command, Is.EqualTo(CommandKind.HelpPrinted));
            Assert.That(output.ToString(), Does.Contain(expected));
        }
    }

    [TestCase("tags")]
    [TestCase("branches")]
    [TestCase("prune")]
    [TestCase("remotes")]
    [TestCase("remotes", "--regex", "--match", "[invalid")]
    [TestCase("contains")]
    public void Parse_ExplicitHelp_PrintsUsageOnceWithNothingOnStandardError(params string[] arguments)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var result = CliParser.Parse([.. arguments, "--help"], output, error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Command, Is.EqualTo(CommandKind.HelpPrinted));
            Assert.That(result.HasParseError, Is.False);
            Assert.That(Regex.Count(output.ToString(), "Usage: git-wizard "), Is.EqualTo(1));
            Assert.That(error.ToString(), Is.Empty);
        }
    }

    [Test]
    public void Parse_ContainsWithoutRevisionOrHelp_PrintsUsageAndHintAndReportsParseError()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();

        var result = CliParser.Parse(["contains"], output, error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.HasParseError, Is.True);
            Assert.That(output.ToString(), Does.Contain("Usage: git-wizard contains"));
            Assert.That(error.ToString(), Does.Contain("Specify --help for more information."));
        }
    }

    [TestCase("remotes")]
    [TestCase("contains", "main")]
    public void Parse_RootOnlyOptionIsRefused(params string[] arguments)
    {
        var result = CliParser.Parse(["--all-branches", .. arguments]);

        Assert.That(result.HasParseError, Is.True);
    }
}

using System.Text.Json;
using GitWizard;
using GitWizardTests.TestSupport;
using static GitWizardTests.TestSupport.CliTestInvocation;

namespace GitWizardTests;

/// <summary>
/// An inventory verb whose <c>--save-path</c> cannot be written exits 4 with the error on stderr
/// (docs/report-schema.md, Exit codes) and still prints its report on stdout. The failure is injected by
/// pointing the destination at an existing directory.
/// </summary>
[Category("Slow")]
[TestFixture]
[NonParallelizable]
public class InventorySaveFailureExitCodeTests
{
    [TearDown]
    public void TearDown() => GitWizardLog.SilentMode = true;

    [TestCase("branches")]
    [TestCase("tags")]
    [TestCase("remotes")]
    [TestCase("--sweep")]
    [TestCase("prune")]
    public async Task Verb_WhenSavePathIsADirectory_ExitsFourAndExplainsOnStderr(string verb)
    {
        using var scenario = GitScenarioRepo.Create();
        using var saveRoot = new TempDirectory("gw-save-");
        var saveTarget = Path.Combine(saveRoot.Path, "save-target");
        Directory.CreateDirectory(saveTarget);

        var result = await RunCliInProcessAsync(verb, "--paths", scenario.Path, "--save-path", saveTarget);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.EqualTo(4), result.StandardError);
            Assert.That(result.StandardError, Does.Contain("Failed to save report to"));
            Assert.That(Directory.Exists(saveTarget), Is.True);
            Assert.That(() => JsonDocument.Parse(result.StandardOutput), Throws.Nothing);
        }
    }

    [Test]
    public async Task PruneApply_WhenSaveFailsAfterPruning_StillPrintsWhatWasPrunedAndExitsFour()
    {
        using var scenario = GitScenarioRepo.Create();
        scenario.NewBranch("feature");
        scenario.Commit("feature.txt", "feature", "feature");
        scenario.Checkout("main");
        scenario.SquashMerge("feature");
        using var saveRoot = new TempDirectory("gw-save-");
        var saveTarget = Path.Combine(saveRoot.Path, "save-target");
        Directory.CreateDirectory(saveTarget);

        var result = await RunCliInProcessAsync("prune", "--apply", "--paths", scenario.Path, "--save-path", saveTarget);

        var report = JsonSerializer.Deserialize<PruneReport>(result.StandardOutput)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.EqualTo(4), result.StandardError);
            Assert.That(result.StandardError, Does.Contain("Failed to save report to"));
            Assert.That(report.Candidates.Single(candidate => candidate.Name == "feature").Action,
                Is.EqualTo(PruneCandidate.Deleted));
            Assert.That(scenario.HasBranch("feature"), Is.False);
        }
    }

    [Test]
    public async Task Branches_WhenSavePathIsWhitespace_ExitsFourLikeTheOtherSaveTargets()
    {
        using var scenario = GitScenarioRepo.Create();

        var result = await RunCliInProcessAsync("branches", "--paths", scenario.Path, "--save-path", "   ");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.EqualTo(4), result.StandardError);
            Assert.That(result.StandardError, Does.Contain("Failed to save report to"));
            Assert.That(File.Exists("   "), Is.False);
        }
    }

    [Test]
    public async Task Verb_WhenSavePathIsWritable_WritesTheSameJsonItPrints()
    {
        using var scenario = GitScenarioRepo.Create();
        using var saveRoot = new TempDirectory("gw-save-");
        var savePath = Path.Combine(saveRoot.Path, "branches.json");

        var result = await RunCliInProcessAsync("branches", "--paths", scenario.Path, "--save-path", savePath);
        var saved = await File.ReadAllTextAsync(savePath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.Zero, result.StandardError);
            Assert.That(saved.Trim(), Is.EqualTo(result.StandardOutput.Trim()));
            Assert.That(Directory.GetFiles(saveRoot.Path), Has.Length.EqualTo(1));
        }
    }
}

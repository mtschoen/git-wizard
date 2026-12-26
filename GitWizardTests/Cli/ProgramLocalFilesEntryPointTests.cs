using System.Text.Json;
using GitWizard;
using GitWizardTests.TestSupport;
using static GitWizardTests.TestSupport.CliTestInvocation;

namespace GitWizardTests;

// Real temporary cache files preserve permission failures and deletion guards.
[NonParallelizable]
public class ProgramLocalFilesEntryPointTests
{
    [Test]
    [Category("OsSpecific")]
    public async Task Main_ClearCacheFailureWithRebuildReport_KeepsDiagnosticOnStandardErrorAndStandardOutputIsJson()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("Only a read-only directory blocks the delete off Windows, and it also blocks the atomic report save.");
        }

        using var repository = TempRepoFixture.CreateWithInitialCommit();
        using var sandbox = new LocalFilesSandbox();
        var home = sandbox.Path;
        var repositoryListPath = Path.Combine(home, "repositories.txt");
        await File.WriteAllTextAsync(repositoryListPath, repository.Path + Environment.NewLine);
        await File.WriteAllTextAsync(Path.Combine(home, "report.json"), "{}");
        var restore = MakeUndeletable(repositoryListPath);
        try
        {
            var result = await RunCliInProcessAsync(
                "--clear-cache", "--no-mft", "--rebuild-report", "--no-local-commit-count", "--paths", repository.Path, "--json");

            using var document = JsonDocument.Parse(result.StandardOutput);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(document.RootElement.GetProperty("SchemaVersion").GetString(), Is.EqualTo("2.1"));
                Assert.That(result.StandardError, Does.Contain("Caught exception trying to clear cache"));
                Assert.That(result.StandardOutput, Does.Not.Contain("Caught exception"));
            }
        }
        finally
        {
            restore();
        }
    }


    // Makes File.Delete on the repository list fail with a read-only attribute, which leaves the
    // report save working. Elsewhere only a read-only containing directory blocks the delete, and it
    // would also block the atomic report save, so the scenario is Windows-only. Returns the undo action.
    static Action MakeUndeletable(string filePath)
    {
        File.SetAttributes(filePath, FileAttributes.ReadOnly);
        return () => File.SetAttributes(filePath, FileAttributes.Normal);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Main_DeleteAllRefusalIsNonzeroAndDoesNotContinue(bool alsoClear)
    {
        using var sandbox = new LocalFilesSandbox();
        Assert.That(Environment.GetEnvironmentVariable("GITWIZARD_HOME"), Is.Not.Null.And.Not.Empty);
        var cache = MftIndexCachePolicy.GetCacheRoot(LocalFiles.GetLocalFilesPath());
        Directory.CreateDirectory(cache);
        var sentinel = Path.Combine(cache, "sentinel.mlix");
        var list = LocalFiles.GetCachedRepositoryListPath();
        await File.WriteAllTextAsync(sentinel, "retained");
        await File.WriteAllTextAsync(list, "repository sentinel");
        var arguments = new List<string> { "--delete-all-local-files", "--no-refresh", "--silent" };
        if (alsoClear)
        {
            arguments.Add("--clear-cache");
        }

        var result = await RunCliInProcessAsync([.. arguments]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.EqualTo(1));
            Assert.That(result.StandardError, Does.Contain("mft-index"));
            Assert.That(result.StandardOutput, Is.Empty);
            Assert.That(await File.ReadAllTextAsync(sentinel), Is.EqualTo("retained"));
            Assert.That(await File.ReadAllTextAsync(list), Is.EqualTo("repository sentinel"));
        }
    }
}

using System.Text;
using System.Text.Json.Nodes;
using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

/// <summary>
/// A targeted merge must never publish over an existing report it failed to read (issue 856).
/// The read failure is injected deterministically: the test holds the report open without sharing,
/// so the reader's open fails with an <see cref="IOException"/> on every platform. A malformed
/// report keeps its separate recovery policy and a missing report is still created.
/// </summary>
[NonParallelizable]
public class GitWizardReportMergeReadFailureTests
{
    const string ExistingContent = "{\"Repositories\":{\"/untouched\":{\"Marker\":\"kept\"}}}";
    bool _previousSilent;

    [SetUp]
    public void SetUp()
    {
        _previousSilent = GitWizardLog.SilentMode;
        GitWizardLog.SilentMode = true;
    }

    [TearDown]
    public void TearDown()
    {
        GitWizardLog.SilentMode = _previousSilent;
    }

    [Test]
    public void MergeIntoFile_WhenExistingReportCannotBeRead_ThrowsAndKeepsOriginalBytes()
    {
        using var directory = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(directory.Path, "report.json");
        File.WriteAllText(savePath, ExistingContent);

        using (new FileStream(savePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.That(() => GitWizardReport.MergeIntoFile(savePath,
                GitWizardConfiguration.CreateDefaultConfiguration(), []), Throws.InstanceOf<IOException>());
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.ReadAllText(savePath, Encoding.UTF8), Is.EqualTo(ExistingContent));
            Assert.That(Directory.GetFiles(directory.Path), Has.Length.EqualTo(1));
        }
    }

    [Test]
    public async Task MergeIntoFileAsync_WhenExistingReportCannotBeRead_ThrowsAndKeepsOriginalBytes()
    {
        using var directory = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(directory.Path, "report.json");
        await File.WriteAllTextAsync(savePath, ExistingContent);

        using (new FileStream(savePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAsync<IOException>(async () => await GitWizardReport.MergeIntoFileAsync(savePath,
                GitWizardConfiguration.CreateDefaultConfiguration(), []));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await File.ReadAllTextAsync(savePath, Encoding.UTF8), Is.EqualTo(ExistingContent));
            Assert.That(Directory.GetFiles(directory.Path), Has.Length.EqualTo(1));
        }
    }

    [Test]
    public void MergeIntoFile_WhenExistingReportIsMalformed_StillStartsFromAnEmptyReport()
    {
        using var directory = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(directory.Path, "report.json");
        File.WriteAllText(savePath, "{ not json");

        GitWizardReport.MergeIntoFile(savePath, GitWizardConfiguration.CreateDefaultConfiguration(), []);

        Assert.That(File.ReadAllText(savePath), Does.Contain("\"Repositories\""));
    }

    [Test]
    public void MergeIntoFile_WhenExistingReportContainsNonUtf8Bytes_PreservesEntryWithReplacementChar()
    {
        using var directory = new TempDirectory("gw-merge-");
        var savePath = Path.Combine(directory.Path, "report.json");
        var prefix = Encoding.UTF8.GetBytes("{\"Repositories\":{\"/caf");
        var suffix = Encoding.UTF8.GetBytes("\":{\"Marker\":\"kept\"}}}");
        var bytes = new byte[prefix.Length + 1 + suffix.Length];
        prefix.CopyTo(bytes, 0);
        bytes[prefix.Length] = 0xE9;
        suffix.CopyTo(bytes, prefix.Length + 1);
        File.WriteAllBytes(savePath, bytes);

        GitWizardReport.MergeIntoFile(savePath, GitWizardConfiguration.CreateDefaultConfiguration(), []);

        var merged = JsonNode.Parse(File.ReadAllText(savePath, Encoding.UTF8))?.AsObject();
        var repositories = merged?["Repositories"]?.AsObject();
        Assert.That(repositories?["/caf\uFFFD"]?["Marker"]?.GetValue<string>(), Is.EqualTo("kept"));
    }
}

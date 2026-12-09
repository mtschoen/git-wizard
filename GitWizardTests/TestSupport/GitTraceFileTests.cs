using System.Text;

namespace GitWizardTests.TestSupport;

[TestFixture]
public class GitTraceFileTests
{
    const string TraceEvent = "{\"argv\":[\"--porcelain=v2\"]}\n";

    [Test]
    public void ReadAllText_WhileWriterStillHoldsTraceOpen_Issue921ReadsWrittenEvents()
    {
        using var directory = new TempDirectory();
        var tracePath = Path.Combine(directory.Path, "status-trace.json");
        using var writer = OpenSharedWriter(tracePath);

        if (OperatingSystem.IsWindows())
        {
            Assert.Throws<IOException>(() => File.ReadAllText(tracePath),
                "The default reader denies writers, which is the sharing violation of issue 921.");
        }

        Assert.That(GitTraceFile.ReadAllText(tracePath), Does.Contain("--porcelain=v2"));
    }

    [Test]
    public async Task ReadAllTextAsync_WhileWriterStillHoldsTraceOpen_Issue921ReadsWrittenEvents()
    {
        using var directory = new TempDirectory();
        var tracePath = Path.Combine(directory.Path, "status-trace.json");
        await using var writer = OpenSharedWriter(tracePath);

        Assert.That(await GitTraceFile.ReadAllTextAsync(tracePath), Does.Contain("--porcelain=v2"));
    }

    static FileStream OpenSharedWriter(string path)
    {
        var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        writer.Write(Encoding.UTF8.GetBytes(TraceEvent));
        writer.Flush();
        return writer;
    }
}

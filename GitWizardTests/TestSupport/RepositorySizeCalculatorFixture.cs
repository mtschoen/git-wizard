using System.Collections.Concurrent;
using GitWizard;
using LibGit2Sharp;
using MFTLib.Index;
using MFTLibTestExtensions;

namespace GitWizardTests.TestSupport;

// Fixture tree, synthetic MFT coordinator and log capture shared by the size fixtures.
public abstract class RepositorySizeCalculatorFixture
{
    private protected const uint RootRow = 5;
    private protected const string UnsizedFileName = "unsized.bin";
    private protected PackedIndexFixture _files = null!;

    [SetUp]
    public void SetUp() => _files = new PackedIndexFixture();

    [TearDown]
    public void TearDown() => _files.Dispose();

    private protected void WriteFile(string relativePath, int length)
    {
        var path = Path.Combine(_files.TreePath, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[length]);
    }

    private protected string CreateRepositoryDirectory(string relativePath)
    {
        var path = Path.Combine(_files.TreePath, relativePath);
        Directory.CreateDirectory(Path.Combine(path, ".git", "objects"));
        WriteFile(Path.Combine(relativePath, ".git", "objects", "pack"), 700);
        return path;
    }

    // One row per directory and file of the fixture tree, sized from disk like a full MFT scan.
    private protected IEnumerable<SyntheticRow> FullTreeRows()
    {
        yield return new SyntheticRow(RootRow, "root", RootRow)
        {
            IsDirectory = true,
            Attributes = FileAttributes.Directory,
            LastWriteTime = PackedIndexFixture.CompletionTimestamp,
            SequenceNumber = 1
        };
        var rows = new List<SyntheticRow>();
        var nextRow = RootRow + 1;
        AddDirectory(_files.TreePath, RootRow, ref nextRow, rows);
        foreach (var row in rows)
        {
            yield return row;
        }
    }

    private protected static void AddDirectory(string path, uint parent, ref uint nextRow, List<SyntheticRow> rows)
    {
        foreach (var directory in Directory.EnumerateDirectories(path).Order(StringComparer.Ordinal))
        {
            var row = nextRow++;
            rows.Add(new SyntheticRow(row, Path.GetFileName(directory), parent)
            {
                IsDirectory = true,
                Attributes = FileAttributes.Directory,
                LastWriteTime = PackedIndexFixture.CompletionTimestamp,
                SequenceNumber = 1
            });
            AddDirectory(directory, row, ref nextRow, rows);
        }

        foreach (var file in Directory.EnumerateFiles(path).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            rows.Add(new SyntheticRow(nextRow++, name, parent)
            {
                Attributes = FileAttributes.Normal,
                Size = name == UnsizedFileName ? null : new FileInfo(file).Length,
                LastWriteTime = PackedIndexFixture.CompletionTimestamp,
                SequenceNumber = 1
            });
        }
    }

    private protected GitWizardConfiguration Configuration() =>
        new() { SearchPaths = { _files.TreePath }, IncludeTempDirectories = true };

    private protected RepositoryDiscoveryCoordinator CreateCoordinator(
        Func<FileIndexSet, IReadOnlyCollection<string>, CancellationToken, IReadOnlyDictionary<string, long>>? computeSizes = null)
    {
        var producer = new SyntheticMftProducer(_ => FullTreeRows())
        {
            JournalCursor = new SyntheticJournalCursor(PackedIndexFixture.JournalIdentifier, PackedIndexFixture.NextUsn),
            ScanTimestamp = PackedIndexFixture.CompletionTimestamp
        };
        var source = SyntheticIndexSource.Create(producer);
        var configureOptions = _files.ConfigureOptions;
        var dependencies = RepositoryDiscoveryDependencies.CreateDefault(options =>
            configureOptions(options) with { CacheMode = CacheMode.Disabled, MftSource = source });
        if (computeSizes is not null)
        {
            dependencies.ComputeRepositorySizes = computeSizes;
        }

        return new RepositoryDiscoveryCoordinator(dependencies);
    }

    private protected string InitializeRepository()
    {
        var path = Path.Combine(_files.TreePath, "repo");
        using var repository = new Repository(Repository.Init(path));
        var signature = new Signature("test", "test@example.com", DateTimeOffset.UnixEpoch);
        repository.Commit("initial", signature, signature, new CommitOptions { AllowEmptyCommit = true });
        return path;
    }

    private protected static async Task<string> CaptureLogAsync(Func<Task> action)
    {
        var messages = new ConcurrentQueue<string>();
        var previousMethod = GitWizardLog.LogMethod;
        var previousSilent = GitWizardLog.SilentMode;
        // Logging also writes a file under the local-files home; keep it in an owned home and close it afterwards.
        using var sandbox = new LocalFilesSandbox();
        try
        {
            GitWizardLog.LogMethod = message => messages.Enqueue(message ?? string.Empty);
            GitWizardLog.SilentMode = false;
            await action();
        }
        finally
        {
            GitWizardLog.LogMethod = previousMethod;
            GitWizardLog.SilentMode = previousSilent;
            GitWizardLog.CloseCurrentLogFile();
        }

        return string.Join(Environment.NewLine, messages);
    }
}

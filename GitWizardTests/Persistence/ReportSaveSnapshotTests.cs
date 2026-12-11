using System.Reflection;
using System.Text.Json.Nodes;
using GitWizard;
using GitWizardTests.TestSupport;
using LibGit2Sharp;

namespace GitWizardTests;

/// <summary>
/// Pins issue 772: a report is serialized one top-level repository at a time under that repository's
/// refresh gate (so a concurrent top-level or parent-driven Refresh cannot tear or fail the save), and
/// a failed save reaches the caller without corrupting any prior file.
/// </summary>
[NonParallelizable]
public class ReportSaveSnapshotTests
{
    [Test]
    public async Task SaveAsync_WhileRepositoryRefreshIsMidPhase_WaitsForGateAndWritesConsistentState()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        string expectedBranch;
        using (var gitRepository = new Repository(fixture.Path))
        {
            expectedBranch = gitRepository.Head.FriendlyName;
            gitRepository.Network.Remotes.Add("origin", "https://example.invalid/repo.git");
        }

        await File.WriteAllTextAsync(Path.Combine(fixture.Path, "dirty.txt"), "pending");
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "report.json");

        // Warm up serializer metadata before measuring the save thread's lock wait.
        _ = new GitWizardReport { Repositories = { ["warmup"] = new GitWizardRepository("warmup") } }
            .CreateSerializationNode();

        await using var harness = new ConcurrentSaveHarness(fixture.Path, path);
        var (gateContended, existedWhileRefreshPaused) = await harness.RunConcurrentRefreshAndSaveAsync();

        var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        var savedRepository = saved[nameof(GitWizardReport.Repositories)]![fixture.Path]!.AsObject();
        string[] expectedRemotes = ["https://example.invalid/repo.git"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(gateContended, Is.True,
                "Save must contend on the repository's refresh gate while Refresh holds it.");
            Assert.That(existedWhileRefreshPaused, Is.False,
                "Save must wait on the repository's refresh gate before opening or writing the destination file.");
            Assert.That((string?)savedRepository[nameof(GitWizardRepository.CurrentBranch)], Is.EqualTo(expectedBranch));
            Assert.That((bool?)savedRepository[nameof(GitWizardRepository.HasPendingChanges)], Is.True);
            Assert.That((int?)savedRepository[nameof(GitWizardRepository.NumberOfPendingChanges)], Is.EqualTo(1));
            Assert.That(savedRepository[nameof(GitWizardRepository.IsRefreshing)], Is.Null);
            Assert.That(savedRepository[nameof(GitWizardRepository.RemoteUrls)]!.AsArray().Select(node => (string?)node!),
                Is.EqualTo(expectedRemotes));
        }
    }

    [Test]
    public async Task SaveAsync_SerializerFailure_ReachesCallerAndLeavesPreviousFileIntact()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "report.json");
        await File.WriteAllTextAsync(path, "previous contents");

        Assert.ThrowsAsync<System.Text.Json.JsonException>(async () =>
        {
            await using var report = NewReportWithRepositories("a");
            MakeSelfReferencing(report.Repositories.Values.Single());
            await report.SaveAsync(path);
        });

        Assert.That(await File.ReadAllTextAsync(path), Is.EqualTo("previous contents"));
    }

    [Test]
    public async Task SaveAsync_WritesRepositoriesInKeyOrder()
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "report.json");
        await using var report = NewReportWithRepositories("b", "a", "c");

        await report.SaveAsync(path);

        var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        Assert.That(((JsonObject)saved[nameof(GitWizardReport.Repositories)]!).Select(pair => pair.Key),
            Is.EqualTo(report.Repositories.Keys));
    }

    static GitWizardReport NewReportWithRepositories(params string[] names)
    {
        var report = new GitWizardReport();
        foreach (var name in names)
        {
            var workingDirectory = Path.Combine(TempDirectory.SystemTempPath, "gw-snapshot-" + name);
            report.Repositories[workingDirectory] = new GitWizardRepository(workingDirectory);
        }

        return report;
    }

    static void MakeSelfReferencing(GitWizardRepository repository)
    {
        typeof(GitWizardRepository).GetProperty(nameof(GitWizardRepository.Submodules))!
            .SetValue(repository, new SortedDictionary<string, GitWizardRepository?>(StringComparer.Ordinal) { ["self"] = repository },
                BindingFlags.NonPublic | BindingFlags.Instance, null, null, null);
    }

    sealed class ConcurrentSaveHarness : IAsyncDisposable
    {
        readonly string _savePath;
        readonly ManualResetEventSlim _midRefresh = new(false);
        readonly ManualResetEventSlim _releaseRefresh = new(false);
        readonly TaskCompletionSource<bool> _gateContended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly GitWizardReport _report = new();
        readonly GitWizardRepository _repository;
        Exception? _saveException;

        public ConcurrentSaveHarness(string repositoryPath, string savePath)
        {
            _savePath = savePath;
            _repository = new GitWizardRepository(repositoryPath)
            {
                PhaseObserverForTesting = OnPhase,
                RefreshGateContendedForTesting = () => _gateContended.TrySetResult(true)
            };
            _report.Repositories[repositoryPath] = _repository;
        }

        public async Task<(bool GateContended, bool ExistedWhileRefreshPaused)> RunConcurrentRefreshAndSaveAsync()
        {
            var refreshTask = Task.Run(RefreshRepository);
            _midRefresh.Wait();

            var saveThread = new Thread(RunSave) { IsBackground = true };
            saveThread.Start();

            var gateContended = await _gateContended.Task;
            var existedWhileRefreshPaused = File.Exists(_savePath);
            _releaseRefresh.Set();
            await refreshTask;
            saveThread.Join();
            if (_saveException is not null)
            {
                throw new AssertionException("Save threw unexpectedly.", _saveException);
            }

            // Prove no refresh gate stayed held after Save returned: another thread can refresh immediately.
            _repository.PhaseObserverForTesting = null;
            _repository.RefreshGateContendedForTesting = null;
            await Task.Run(RefreshRepository);
            return (gateContended, existedWhileRefreshPaused);
        }

        void OnPhase(int phaseIndex)
        {
            // At phase 4, RefreshHeadInfo (phase 3) has written CurrentBranch while IsRefreshing
            // is true, and pending-changes (phase 4) plus remotes (phase 5) have not run yet.
            if (phaseIndex == 4)
            {
                _midRefresh.Set();
                _releaseRefresh.Wait();
            }
        }

        void RefreshRepository() => _repository.Refresh(computeLocalCommitCount: false);

        void RunSave()
        {
            try
            {
                _report.SaveAsync(_savePath).GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                _saveException = exception;
            }
            finally
            {
                _gateContended.TrySetResult(false);
            }
        }

        public ValueTask DisposeAsync()
        {
            _repository.PhaseObserverForTesting = null;
            _repository.RefreshGateContendedForTesting = null;
            _releaseRefresh.Set();
            _midRefresh.Dispose();
            _releaseRefresh.Dispose();
            return _report.DisposeAsync();
        }
    }
}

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
    [TestCase(false, TestName = "Save_WhileRepositoryRefreshIsMidPhase_WaitsForGateAndWritesConsistentState_Issue772")]
    [TestCase(true, TestName = "SaveAsync_WhileRepositoryRefreshIsMidPhase_WaitsForGateAndWritesConsistentState_Issue772")]
    public async Task Save_WhileRepositoryRefreshIsMidPhase_WaitsForGateAndWritesConsistentState(bool asyncSave)
    {
        var previousSilent = GitWizardLog.SilentMode;
        GitWizardLog.SilentMode = true;
        try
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

            await using var harness = new ConcurrentSaveHarness(fixture.Path, path, asyncSave);
            var existedWhileRefreshPaused = await harness.RunConcurrentRefreshAndSaveAsync();

            var saved = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
            var savedRepository = saved[nameof(GitWizardReport.Repositories)]![fixture.Path]!.AsObject();
            string[] expectedRemotes = ["https://example.invalid/repo.git"];
            using (Assert.EnterMultipleScope())
            {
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
        finally
        {
            GitWizardLog.SilentMode = previousSilent;
        }
    }

    [TestCase(false, TestName = "Save_SerializerFailure_ReachesCallerAndLeavesPreviousFileIntact_Issue772")]
    [TestCase(true, TestName = "SaveAsync_SerializerFailure_ReachesCallerAndLeavesPreviousFileIntact_Issue772")]
    public async Task Save_SerializerFailure_ReachesCallerAndLeavesPreviousFileIntact(bool asyncSave)
    {
        using var directory = new TempDirectory();
        var path = Path.Combine(directory.Path, "report.json");
        await File.WriteAllTextAsync(path, "previous contents");

        if (asyncSave)
        {
            Assert.ThrowsAsync<System.Text.Json.JsonException>(async () =>
            {
                await using var report = NewReportWithRepositories("a");
                MakeSelfReferencing(report.Repositories.Values.Single());
                await report.SaveAsync(path);
            });
        }
        else
        {
            Assert.Throws<System.Text.Json.JsonException>(() =>
            {
                var report = NewReportWithRepositories("a");
                try
                {
                    MakeSelfReferencing(report.Repositories.Values.Single());
                    report.Save(path);
                }
                finally
                {
                    report.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            });
        }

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
            .SetValue(repository, new SortedDictionary<string, GitWizardRepository?> { ["self"] = repository },
                BindingFlags.NonPublic | BindingFlags.Instance, null, null, null);
    }

    sealed class ConcurrentSaveHarness : IAsyncDisposable
    {
        readonly string _savePath;
        readonly bool _asyncSave;
        readonly ManualResetEventSlim _midRefresh = new(false);
        readonly ManualResetEventSlim _releaseRefresh = new(false);
        readonly GitWizardReport _report = new() { SchemaVersion = "0.0" };
        readonly GitWizardRepository _repository;
        Exception? _saveException;

        public ConcurrentSaveHarness(string repositoryPath, string savePath, bool asyncSave)
        {
            _savePath = savePath;
            _asyncSave = asyncSave;
            _repository = new GitWizardRepository(repositoryPath)
            {
                PhaseObserverForTesting = OnPhase
            };
            _report.Repositories[repositoryPath] = _repository;
        }

        public async Task<bool> RunConcurrentRefreshAndSaveAsync()
        {
            var refreshTask = Task.Run(RefreshRepository);
            Assert.That(_midRefresh.Wait(TestTimeouts.ShortHangGuard), Is.True);

            var saveThread = new Thread(RunSave) { IsBackground = true };
            saveThread.Start();

            await AsyncCondition.WaitUntilAsync(
                () => !saveThread.IsAlive ||
                      (_report.SchemaVersion == GitWizardReport.CurrentSchemaVersion &&
                       (saveThread.ThreadState & ThreadState.WaitSleepJoin) != 0),
                TestTimeouts.ShortHangGuard);

            var existedWhileRefreshPaused = File.Exists(_savePath);
            _releaseRefresh.Set();
            await refreshTask;
            Assert.That(saveThread.Join(TestTimeouts.ShortHangGuard), Is.True);
            if (_saveException is not null)
            {
                throw new AssertionException("Save threw unexpectedly.", _saveException);
            }

            // Prove no refresh gate stayed held after Save returned: another thread can refresh immediately.
            _repository.PhaseObserverForTesting = null;
            await Task.Run(RefreshRepository);
            return existedWhileRefreshPaused;
        }

        void OnPhase(int phaseIndex)
        {
            // At phase 4, RefreshHeadInfo (phase 3) has written CurrentBranch while IsRefreshing
            // is true, and pending-changes (phase 4) plus remotes (phase 5) have not run yet.
            if (phaseIndex == 4)
            {
                _midRefresh.Set();
                Assert.That(_releaseRefresh.Wait(TestTimeouts.ShortHangGuard), Is.True);
            }
        }

        void RefreshRepository() => _repository.Refresh(computeLocalCommitCount: false);

        void RunSave()
        {
            try
            {
                if (_asyncSave)
                {
                    _report.SaveAsync(_savePath).GetAwaiter().GetResult();
                }
                else
                {
                    _report.Save(_savePath);
                }
            }
            catch (Exception exception)
            {
                _saveException = exception;
            }
        }

        public ValueTask DisposeAsync()
        {
            _releaseRefresh.Set();
            _midRefresh.Dispose();
            _releaseRefresh.Dispose();
            return _report.DisposeAsync();
        }
    }
}

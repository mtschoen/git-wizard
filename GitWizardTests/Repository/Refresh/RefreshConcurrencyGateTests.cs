using System.Collections.Concurrent;
using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

/// <summary>
/// Covers the per-repository refresh gate (docs/architecture.md "Refresh concurrency"):
/// two overlapping <see cref="GitWizardRepository.Refresh"/> calls on the SAME repository object
/// (e.g. a Live-watch refresh racing a batch refresh) must serialize rather than interleave their
/// field writes.
/// </summary>
public class RefreshConcurrencyGateTests
{
    [Test]
    public async Task Refresh_ConcurrentCallsOnOneRepository_DoNotInterleave()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var repository = new GitWizardRepository(fixture.Path);

        using var coordinator = new ConcurrentRefreshCoordinator(repository);
        repository.PhaseObserverForTesting = coordinator.OnPhase;
        var first = Task.Run(coordinator.RunFirstRefresh);
        var second = Task.Run(coordinator.RunSecondRefresh);
        coordinator.Start();
        await Task.WhenAll(first, second);

        var sequence = coordinator.PhaseLog.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sequence.Select(entry => entry.InvocationId).Distinct(), Is.EquivalentTo([1, 2]),
                "Expected the phase observer to fire at least once per Refresh call.");
            Assert.That(IsSerialized(sequence), Is.True,
                "Expected one Refresh call's phases to complete before the other's begin. Recorded sequence: " +
                Describe(sequence));
        }
    }

    [Test]
    public void IsSerialized_SequentialCallsOnOneWorker_ReturnsTrue()
    {
        (int InvocationId, int PhaseIndex)[] trace = [(1, 0), (1, 1), (1, 2), (2, 0), (2, 1), (2, 2)];

        Assert.That(IsSerialized(trace), Is.True);
    }

    [Test]
    public void IsSerialized_InterleavedCalls_ReturnsFalse()
    {
        (int InvocationId, int PhaseIndex)[] trace = [(1, 0), (2, 0), (1, 1), (2, 1)];

        Assert.That(IsSerialized(trace), Is.False);
    }

    /// <summary>
    /// A trace is serialized when no invocation resumes after another invocation has recorded a
    /// phase, which holds whether the two calls ran on one worker or on two.
    /// </summary>
    static bool IsSerialized(IReadOnlyList<(int InvocationId, int PhaseIndex)> sequence)
    {
        HashSet<int> finished = [];
        var current = 0;
        foreach (var (invocation, _) in sequence)
        {
            if (invocation == current)
            {
                continue;
            }

            if (finished.Contains(invocation))
            {
                return false;
            }

            _ = finished.Add(current);
            current = invocation;
        }

        return true;
    }

    static string Describe(IEnumerable<(int InvocationId, int PhaseIndex)> sequence) =>
        string.Join(", ", sequence.Select(entry => $"(call {entry.InvocationId}, phase {entry.PhaseIndex})"));

    [Test]
    public async Task RefreshWithOutcome_ConcurrentCalls_ReturnPerCallOutcomes()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        var repository = new GitWizardRepository(fixture.Path);
        using var coordinator = new OutcomeRefreshCoordinator(repository);
        repository.PhaseObserverForTesting = coordinator.OnPhase;

        var first = Task.Run(coordinator.RunRefresh);
        Assert.That(coordinator.WaitForFirst(), Is.True);
        var second = Task.Run(coordinator.RunRefresh);
        coordinator.ReleaseFirst();
        var outcomes = await Task.WhenAll(first, second);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcomes[0], Is.EqualTo(RepositoryRefreshOutcome.TransientFailure));
            Assert.That(outcomes[1], Is.EqualTo(RepositoryRefreshOutcome.Success));
        }
    }

    sealed class OutcomeRefreshCoordinator(GitWizardRepository repository) : IDisposable
    {
        readonly ManualResetEventSlim _firstStarted = new(false);
        readonly ManualResetEventSlim _releaseFirst = new(false);
        int _callCount;

        public void OnPhase(int _)
        {
            if (Interlocked.Increment(ref _callCount) != 1)
            {
                return;
            }

            _firstStarted.Set();
            _releaseFirst.Wait(TestTimeouts.ShortHangGuard);
            throw new InvalidOperationException("transient failure");
        }

        public bool WaitForFirst() => _firstStarted.Wait(TestTimeouts.ShortHangGuard);

        public void ReleaseFirst() => _releaseFirst.Set();

        public RepositoryRefreshOutcome RunRefresh() => repository.RefreshWithOutcome();

        public void Dispose()
        {
            _firstStarted.Dispose();
            _releaseFirst.Dispose();
        }
    }

    /// <summary>
    /// Runs two refreshes and records phases per invocation. Each call is identified by an ambient
    /// invocation id, not by its pool thread: two Task.Run calls may execute back to back on one
    /// worker, so thread identity cannot tell a serialized pair from an interleaved one.
    /// </summary>
    sealed class ConcurrentRefreshCoordinator(GitWizardRepository repository) : IDisposable
    {
        readonly ManualResetEventSlim _startSignal = new(false);
        readonly ManualResetEventSlim _secondStarted = new(false);
        readonly AsyncLocal<int> _invocationId = new();

        public ConcurrentQueue<(int InvocationId, int PhaseIndex)> PhaseLog { get; } = new();

        public void Start() => _startSignal.Set();

        public void OnPhase(int phaseIndex)
        {
            PhaseLog.Enqueue((_invocationId.Value, phaseIndex));
            if (_invocationId.Value == 1 && phaseIndex == 0)
            {
                // Hold the first call inside its refresh until the second has been started, so an
                // unguarded Refresh would overlap the two. The second signals before it calls
                // Refresh, so a correct gate cannot deadlock here.
                _ = _secondStarted.Wait(TestTimeouts.ShortHangGuard);
                Thread.Yield();
            }
        }

        public void RunFirstRefresh() => RunRefresh(1);

        public void RunSecondRefresh() => RunRefresh(2);

        void RunRefresh(int invocationId)
        {
            _invocationId.Value = invocationId;
            _startSignal.Wait();
            if (invocationId == 2)
            {
                _secondStarted.Set();
            }

            repository.Refresh();
        }

        public void Dispose()
        {
            _startSignal.Dispose();
            _secondStarted.Dispose();
        }
    }
}

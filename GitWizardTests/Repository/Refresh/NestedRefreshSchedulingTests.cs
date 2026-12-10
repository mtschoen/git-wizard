using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

[Category("Slow")]
public class NestedRefreshSchedulingTests
{
    [Test]
    public void Refresh_MultipleSubmodules_DoNotOverlap_Issue453()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddInitializedSubmodule("sub-one");
        fixture.AddInitializedSubmodule("sub-two");
        var probe = new RefreshOverlapProbe();
        var onPhase = probe.OnPhase;
        var handler = new RecordingUpdateHandler
        {
            CreatingSubmodule = (_, submodule) => submodule.PhaseObserverForTesting = onPhase,
        };
        var repository = new GitWizardRepository(fixture.Path);

        repository.Refresh(handler);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(probe.EntryThreadIds, Has.Count.EqualTo(2));
            Assert.That(probe.EntryThreadIds, Has.All.EqualTo(Environment.CurrentManagedThreadId),
                "Nested submodule refreshes left the outer refresh worker.");
            Assert.That(probe.MaximumActive, Is.EqualTo(1),
                "Nested submodule refreshes multiplied concurrency beyond the outer refresh worker.");
        }
    }

    [Test]
    public void Refresh_MultipleWorktrees_DoNotOverlap_Issue453()
    {
        using var fixture = TempRepoFixture.CreateWithInitialCommit();
        fixture.AddWorktree("worktree-one");
        fixture.AddWorktree("worktree-two");
        var probe = new RefreshOverlapProbe();
        var onPhase = probe.OnPhase;
        var handler = new RecordingUpdateHandler
        {
            CreatingWorktree = worktree => worktree.PhaseObserverForTesting = onPhase,
        };
        var repository = new GitWizardRepository(fixture.Path);

        repository.Refresh(handler);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(probe.EntryThreadIds, Has.Count.EqualTo(2));
            Assert.That(probe.EntryThreadIds, Has.All.EqualTo(Environment.CurrentManagedThreadId),
                "Nested worktree refreshes left the outer refresh worker.");
            Assert.That(probe.MaximumActive, Is.EqualTo(1),
                "Nested worktree refreshes multiplied concurrency beyond the outer refresh worker.");
        }
    }
}

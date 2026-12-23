using GitWizard;

namespace GitWizardTests;

/// <summary>The readiness verdict over repositories built in memory (git-wizard#1227).</summary>
public class ReadinessEvaluationTests
{
    static readonly string Root = Path.GetFullPath("work");

    static GitWizardRepository Ready(string? path = null) => new(path ?? Root)
    {
        CurrentBranch = "main",
        RemoteDefaultBranch = "main",
        ContainsRemoteDefaultBranch = true,
        IsHeadOnRemote = true
    };

    // The verdict must never disagree with the report's own publish-ready answer.
    static ReadinessResult Evaluate(GitWizardRepository repository)
    {
        var result = ReadinessCheck.Evaluate(repository);
        Assert.That(result.Verdict == ReadinessVerdict.Ready, Is.EqualTo(repository.IsPublishReady));
        return result;
    }

    static void AssertVerdict(ReadinessResult result, ReadinessVerdict verdict, string reason)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Verdict, Is.EqualTo(verdict));
            Assert.That(result.Reasons.Select(entry => entry.Description), Has.Some.Contains(reason));
        }
    }

    static GitWizardRepository WithSubmodule(GitWizardRepository parent, string name, GitWizardRepository child)
    {
        parent.Submodules ??= new(StringComparer.Ordinal);
        parent.Submodules[Path.Combine(parent.WorkingDirectory!, name)] = child;
        return parent;
    }

    [Test]
    public void Evaluate_OnTheDefaultBranch_IsReadyWithoutReasons()
    {
        var result = Evaluate(Ready());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Verdict, Is.EqualTo(ReadinessVerdict.Ready));
            Assert.That(result.Reasons, Is.Empty);
        }
    }

    [Test]
    public void Evaluate_DetachedHead_IsReady()
    {
        var repository = Ready();
        repository.CurrentBranch = "(no branch)";
        repository.IsDetachedHead = true;

        Assert.That(Evaluate(repository).Verdict, Is.EqualTo(ReadinessVerdict.Ready));
    }

    [Test]
    public void Evaluate_UncommittedChanges_IsNotReady()
    {
        var repository = Ready();
        repository.HasPendingChanges = true;

        AssertVerdict(Evaluate(repository), ReadinessVerdict.NotReady, "uncommitted changes");
    }

    [Test]
    public void Evaluate_UnpushedHead_IsNotReady()
    {
        var repository = Ready();
        repository.IsHeadOnRemote = false;

        AssertVerdict(Evaluate(repository), ReadinessVerdict.NotReady, "not pushed");
    }

    [Test]
    public void Evaluate_BehindUpstream_IsNotReady()
    {
        var repository = Ready();
        repository.BehindRemoteCount = 3;

        AssertVerdict(Evaluate(repository), ReadinessVerdict.NotReady, "behind its upstream by 3");
    }

    [Test]
    public void Evaluate_MissingTheRemoteDefaultTip_IsNotReady()
    {
        var repository = Ready();
        repository.ContainsRemoteDefaultBranch = false;

        AssertVerdict(Evaluate(repository), ReadinessVerdict.NotReady, "does not contain the tip");
    }

    [Test]
    public void Evaluate_FeatureBranch_IsNotReady()
    {
        var repository = Ready();
        repository.CurrentBranch = "feature";

        AssertVerdict(Evaluate(repository), ReadinessVerdict.NotReady, "on branch 'feature'");
    }

    [Test]
    public void Evaluate_UnresolvedDefaultBranch_IsUnknown()
    {
        var repository = Ready();
        repository.RemoteDefaultBranch = null;
        repository.ContainsRemoteDefaultBranch = false;

        AssertVerdict(Evaluate(repository), ReadinessVerdict.Unknown, "cannot be resolved");
    }

    [Test]
    public void Evaluate_FailedFetch_IsUnknown()
    {
        var repository = Ready();
        repository.RefreshError = "Fetch failed: git fetch --all exited with code 128";

        AssertVerdict(Evaluate(repository), ReadinessVerdict.Unknown, "Fetch failed");
    }

    [Test]
    public void Evaluate_FailedFetchAndUncommittedChanges_IsNotReadyAndKeepsBoth()
    {
        var repository = Ready();
        repository.RefreshError = "Fetch failed: git fetch --all timed out";
        repository.HasPendingChanges = true;

        var result = Evaluate(repository);

        AssertVerdict(result, ReadinessVerdict.NotReady, "uncommitted changes");
        Assert.That(result.Reasons.Count(reason => reason.IsUnknown), Is.EqualTo(1));
    }

    [Test]
    public void Evaluate_FailedRefresh_IsUnknownAndClaimsNothingElse()
    {
        var repository = new GitWizardRepository(Root) { RefreshError = "Not a git repository" };

        var result = Evaluate(repository);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Verdict, Is.EqualTo(ReadinessVerdict.Unknown));
            Assert.That(result.Reasons, Has.Count.EqualTo(1));
        }
    }

    [TestCase(SubmoduleHealthStatus.StaleUpstream, ReadinessVerdict.NotReady)]
    [TestCase(SubmoduleHealthStatus.WrongRef, ReadinessVerdict.NotReady)]
    [TestCase(SubmoduleHealthStatus.Uninitialized, ReadinessVerdict.NotReady)]
    [TestCase(SubmoduleHealthStatus.UpstreamUnknown, ReadinessVerdict.Unknown)]
    public void Evaluate_UnhealthySubmodule_NamesIt(SubmoduleHealthStatus status, ReadinessVerdict verdict)
    {
        var repository = Ready();
        repository.SubmoduleHealth["lib"] = new SubmoduleHealthInfo { Path = "lib", Status = status };

        AssertVerdict(Evaluate(repository), verdict, "submodule lib:");
    }

    [Test]
    public void Evaluate_UnpushedNestedSubmodule_IsNotReadyAndNamesItsPath()
    {
        var nested = Ready(Path.Combine(Root, "lib", "inner"));
        nested.IsHeadOnRemote = false;
        var library = WithSubmodule(Ready(Path.Combine(Root, "lib")), "inner", nested);

        AssertVerdict(Evaluate(WithSubmodule(Ready(), "lib", library)), ReadinessVerdict.NotReady, "submodule lib/inner: HEAD is not");
    }

    [Test]
    public void Evaluate_SubmoduleFetchFailure_IsUnknownAndNamesIt()
    {
        var library = Ready(Path.Combine(Root, "lib"));
        library.RefreshError = "Fetch failed: git fetch --all exited with code 128";

        AssertVerdict(Evaluate(WithSubmodule(Ready(), "lib", library)), ReadinessVerdict.Unknown, "submodule lib: unknown");
    }
}

using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

[TestFixture]
[NonParallelizable]
public class PathAdmissionTests
{
    static readonly PathAdmissionContext WindowsNames = new() { AppliesWindowsNameRules = true };

    static PathAdmissionContext Candidate(bool skipHiddenDirectories = false) =>
        PathAdmissionContext.Candidate(new PathAdmissionScope([@"C:\repos"], [], [], true, skipHiddenDirectories)) with
        {
            AppliesWindowsNameRules = true
        };

    [TestCase(@"C:\repos\work.")]
    [TestCase(@"C:\repos\work ")]
    [TestCase(@"C:\repos\work.\repository")]
    [TestCase(@"C:\repos\work \")]
    [TestCase("work...")]
    [TestCase("C:/repos/work./repository")]
    public void FolderNameEndingInAPeriodOrASpace_IsRefusedOnWindowsOnly(string path)
    {
        var refused = PathAdmission.Evaluate(path, WindowsNames);
        var elsewhere = PathAdmission.Evaluate(path, WindowsNames with { AppliesWindowsNameRules = false });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refused.Refusal, Is.EqualTo(PathRefusal.UnsupportedWindowsName));
            Assert.That(refused.AdmittedPath, Is.Null);
            Assert.That(refused.Reason, Does.Contain($"'{path}'"));
            Assert.That(elsewhere.AdmittedPath, Is.EqualTo(path));
        }
    }

    [TestCase(".")]
    [TestCase("..")]
    [TestCase(@"..\repository")]
    [TestCase(@"C:\repos\.\repository")]
    [TestCase(@"C:\repos\.hidden\a.b c\repository")]
    [TestCase(@"\\server\share\repository\")]
    public void NavigationAndInteriorPeriodsAndSpaces_AreAdmitted(string path) =>
        Assert.That(PathAdmission.Evaluate(path, WindowsNames).AdmittedPath, Is.EqualTo(path));

    [TestCase("  /repository", "/repository")]
    [TestCase("  /repository  ", null)]
    public void Padding_IsTrimmedOnlyBeforeThePathOnWindows(string path, string? expected)
    {
        var context = PathAdmissionContext.SavedRepository with { AppliesWindowsNameRules = true };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PathAdmission.Evaluate(path, context).AdmittedPath, Is.EqualTo(expected));
            Assert.That(PathAdmission.Evaluate(path, context with { AppliesWindowsNameRules = false }).AdmittedPath,
                Is.EqualTo("/repository"));
        }
    }

    [Test]
    public void Require_RefusedPath_ThrowsTheReasonEvaluateReturns()
    {
        const string path = @"C:\repos\typed.";

        var exception = Assert.Throws<PathRefusedException>(() => PathAdmission.Require(path, WindowsNames));

        Assert.That(exception!.Message, Is.EqualTo(PathAdmission.Evaluate(path, WindowsNames).Reason));
    }

    [Test]
    public void Evaluate_LogsAnUnsupportedNameOnce_AndNeverAConfiguredExclusion()
    {
        var path = $@"C:\repos\{Guid.NewGuid():N}.";
        var messages = new List<string?>();
        var originalSink = GitWizardLog.TypedLogMethod;
        GitWizardLog.TypedLogMethod = (message, _) => messages.Add(message);
        try
        {
            PathAdmission.Evaluate(path, WindowsNames);
            PathAdmission.Evaluate(path, Candidate());
            PathAdmission.Evaluate(@"D:\elsewhere\outside.", Candidate());
        }
        finally
        {
            GitWizardLog.TypedLogMethod = originalSink;
        }

        Assert.That(messages, Has.Exactly(1).Items);
        Assert.That(messages.Single(), Does.Contain(path));
    }

    [Test]
    public void Evaluate_InSilentMode_StillWritesAnUnsupportedNameToThePlainSink()
    {
        // The inventory commands run silent with the plain sink on stderr.
        var path = $@"C:\repos\{Guid.NewGuid():N}.";
        var messages = new List<string?>();
        var (originalSink, originalTypedSink, originalSilentMode) =
            (GitWizardLog.LogMethod, GitWizardLog.TypedLogMethod, GitWizardLog.SilentMode);
        (GitWizardLog.LogMethod, GitWizardLog.TypedLogMethod, GitWizardLog.SilentMode) = (messages.Add, null, true);
        try
        {
            PathAdmission.Evaluate(path, Candidate());
        }
        finally
        {
            (GitWizardLog.LogMethod, GitWizardLog.TypedLogMethod, GitWizardLog.SilentMode) =
                (originalSink, originalTypedSink, originalSilentMode);
        }

        Assert.That(messages, Has.Exactly(1).Items);
        Assert.That(messages.Single(), Does.Contain(path));
    }

    [TestCase(@"C:\repos\repository", null)]
    [TestCase(@"C:\repos\repository\.GIT\modules\child", PathRefusal.InsideGitDirectory)]
    [TestCase(@"C:\elsewhere\repository", PathRefusal.OutsideScope)]
    [TestCase(@"C:\repos\repository.git", null)]
    public void Candidate_IsJudgedByScopeAndGitDirectory(string path, object? expected) =>
        Assert.That(PathAdmission.Evaluate(path, Candidate()).Refusal, Is.EqualTo((PathRefusal?)expected));

    [Test]
    public void Candidate_AlreadyRetained_NeedsNoSearchRoot() =>
        Assert.That(PathAdmission.Evaluate(@"D:\kept\repository", Candidate() with { IsRetained = true }).IsAdmitted, Is.True);

    [TestCase(true, true, false)]
    [TestCase(true, false, true)]
    [TestCase(false, true, true)]
    public void Candidate_ConsultsTheHiddenAttributeOnlyWhenHiddenDirectoriesAreSkipped(
        bool skipHiddenDirectories, bool ancestorIsHidden, bool expectedAdmitted)
    {
        var observedDepth = 0;
        var context = Candidate(skipHiddenDirectories) with
        {
            HasHiddenAttributeWithin = (_, depth) =>
            {
                observedDepth = depth;
                return ancestorIsHidden;
            }
        };

        var isAdmitted = PathAdmission.Evaluate(@"C:\repos\plain\repository", context).IsAdmitted;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isAdmitted, Is.EqualTo(expectedAdmitted));
            Assert.That(observedDepth, Is.EqualTo(skipHiddenDirectories ? 2 : 0));
        }
    }

    [Test, Platform("Win")]
    [Category("OsSpecific")]
    public void Candidate_ReadsTheHiddenAttributeFromDisk()
    {
        using var directory = new TempDirectory("gw-hidden-");
        var hidden = Path.Combine(directory.Path, "hidden");
        var repository = Path.Combine(hidden, "repository");
        Directory.CreateDirectory(repository);
        File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Below(directory.Path, repository), Is.EqualTo(PathRefusal.Hidden));
            Assert.That(Below(hidden, repository), Is.Null, "The search root itself is not judged.");
            Assert.That(Below(directory.Path, Path.Combine(directory.Path, "missing", "repository")), Is.Null,
                "An ancestor that cannot be read is not hidden.");
        }

        static PathRefusal? Below(string searchRoot, string candidate) =>
            PathAdmission.Evaluate(candidate, PathAdmissionContext.Candidate(
                new PathAdmissionScope([searchRoot], [], [], true, true)) with
            { HasHiddenAttributeWithin = PathAdmission.HasHiddenAttributeOnDisk }).Refusal;
    }

    [TestCase("child", true)]
    [TestCase("nested/child", true)]
    [TestCase("../sibling", false)]
    [TestCase("nested/./child", false)]
    [TestCase("/rooted", false)]
    [TestCase(" ", false)]
    public void Submodule_MustStayBelowItsParent(string path, bool expected)
    {
        var parent = Path.Combine("parent", "repository");

        var result = PathAdmission.Evaluate(path, PathAdmissionContext.Submodule(parent));

        Assert.That(result.AdmittedPath, Is.EqualTo(expected ? Path.Combine(parent, path) : null));
    }
}

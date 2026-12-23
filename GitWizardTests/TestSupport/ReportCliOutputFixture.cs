using GitWizard;

namespace GitWizardTests.TestSupport;

// The isolated console and log sinks shared by the report output fixtures.
public abstract class ReportCliOutputFixture
{
    private protected LocalFilesSandbox? _sandbox;
    private protected string _temporaryHome = null!;
    private protected TextWriter _originalOut = null!;
    private protected TextWriter _originalError = null!;
    private protected Action<string?> _originalLogMethod = null!;
    private protected Action<string?, GitWizardLog.LogType>? _originalTypedLogMethod;
    private protected bool _originalSilentMode;
    private protected bool _originalVerboseMode;
    private protected StringWriter _consoleOut = null!;
    private protected StringWriter _consoleError = null!;

    [SetUp]
    public void SetUp()
    {
        _sandbox = new LocalFilesSandbox();
        _temporaryHome = _sandbox.Path;
        _originalOut = Console.Out;
        _originalError = Console.Error;
        _originalLogMethod = GitWizardLog.LogMethod;
        _originalTypedLogMethod = GitWizardLog.TypedLogMethod;
        _originalSilentMode = GitWizardLog.SilentMode;
        _originalVerboseMode = GitWizardLog.VerboseMode;
        _consoleOut = new StringWriter();
        _consoleError = new StringWriter();
        Console.SetOut(_consoleOut);
        Console.SetError(_consoleError);
        GitWizardLog.LogMethod = Console.WriteLine;
        GitWizardLog.SilentMode = false;
        GitWizardLog.VerboseMode = false;
    }

    [TearDown]
    public void TearDown()
    {
        Console.SetOut(_originalOut);
        Console.SetError(_originalError);
        GitWizardLog.LogMethod = _originalLogMethod;
        GitWizardLog.TypedLogMethod = _originalTypedLogMethod;
        GitWizardLog.SilentMode = _originalSilentMode;
        GitWizardLog.VerboseMode = _originalVerboseMode;
        _consoleOut.Dispose();
        _consoleError.Dispose();
        _sandbox?.Dispose();
        _sandbox = null;
    }
}

using GitWizard;
using GitWizardTests.TestSupport;

namespace GitWizardTests;

// Logging tests exercise logging sink behavior, silent mode, and failure propagation.
[NonParallelizable]
public class GitWizardLogTests : GitWizardLogFixture
{
    [TestCase(false, "Test message", GitWizardLog.LogType.Info)]
    [TestCase(true, "should not appear", GitWizardLog.LogType.Verbose)]
    [TestCase(false, "Error occurred", GitWizardLog.LogType.Error)]
    [TestCase(false, "Warning message", GitWizardLog.LogType.Warning)]
    public void Log_SilentMode_DoesNotOutput(bool verbose, string message, GitWizardLog.LogType logType)
    {
        GitWizardLog.VerboseMode = verbose;
        GitWizardLog.SilentMode = true;
        var output = string.Empty;
        GitWizardLog.LogMethod = msg => output = msg!;

        GitWizardLog.Log(message, logType);

        Assert.That(output, Is.Empty);
    }

    [TestCase(false, "Verbose message", GitWizardLog.LogType.Verbose, null)]
    [TestCase(true, "Verbose message", GitWizardLog.LogType.Verbose, "Verbose")]
    [TestCase(false, "Debug message", GitWizardLog.LogType.Debug, null)]
    [TestCase(true, "Debug message", GitWizardLog.LogType.Debug, "Debug")]
    [TestCase(false, "Error occurred", GitWizardLog.LogType.Error, "Error")]
    [TestCase(false, "Warning message", GitWizardLog.LogType.Warning, "Warning")]
    public void Log_VerboseModeAndLogType_GateOutput(bool verbose, string message, GitWizardLog.LogType logType, string? expectedLabel)
    {
        GitWizardLog.VerboseMode = verbose;
        var output = string.Empty;
        GitWizardLog.LogMethod = msg => output = msg!;

        GitWizardLog.Log(message, logType);

        if (expectedLabel is null)
        {
            Assert.That(output, Is.Empty);
            return;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(output, Does.Contain(expectedLabel));
            Assert.That(output, Does.Contain(message));
        }
    }

    [Test]
    public void Log_VerboseEnabled_NonVerboseMessage_StillOutputs()
    {
        GitWizardLog.VerboseMode = true;
        GitWizardLog.SilentMode = false;
        var output = string.Empty;
        GitWizardLog.LogMethod = msg => output = msg!;

        GitWizardLog.Log("info message");

        Assert.That(output, Does.Contain("info message"));
    }

    [Test]
    public void Log_OutputsFormattedMessage()
    {
        var output = string.Empty;
        GitWizardLog.LogMethod = msg => output = msg!;

        GitWizardLog.Log("Hello world");

        Assert.That(output, Does.Contain("Hello world"));
        Assert.That(output, Does.Contain("Info"));
        Assert.That(output, Does.Contain("["));
    }

    [Test]
    public void LogException_OutputsExceptionMessage()
    {
        var output = string.Empty;
        GitWizardLog.LogMethod = msg =>
        {
            if (output.Length == 0 && msg is not null)
            {
                output = msg;
            }
        };

        var exception = new InvalidOperationException("Something went wrong");
        GitWizardLog.LogException(exception);

        Assert.That(output, Does.Contain("Something went wrong"));
    }

    [Test]
    public void LogException_WithMessage_OutputsMessage()
    {
        var outputs = new List<string>();
        GitWizardLog.LogMethod = msg =>
        {
            if (msg is not null)
            {
                outputs.Add(msg);
            }
        };

        var exception = new InvalidOperationException("Inner error");
        GitWizardLog.LogException(exception, "Context message");

        Assert.That(outputs, Has.Count.GreaterThan(0));
        Assert.That(outputs[0], Does.Contain("Context message"));
    }

    [Test]
    public void LogException_WithInnerException_OutputsInner()
    {
        var outputs = new List<string>();
        GitWizardLog.LogMethod = msg =>
        {
            if (msg is not null)
            {
                outputs.Add(msg);
            }
        };

        var inner = new InvalidOperationException("Inner detail");
        var outer = new AggregateException("Outer", inner);
        GitWizardLog.LogException(outer);

        Assert.That(string.Join("\n", outputs), Does.Contain("Inner detail"));
    }

    [Test]
    public void LogException_InnerExceptionLabel_ShowsInnerExceptionText()
    {
        var outputs = new List<string>();
        GitWizardLog.LogMethod = msg =>
        {
            if (msg is not null)
            {
                outputs.Add(msg);
            }
        };

        var inner = new InvalidOperationException("Inner exception text");
        var outer = new InvalidOperationException("Outer exception", inner);
        GitWizardLog.LogException(outer);

        Assert.That(outputs, Does.Contain("Inner exception:"));
    }

    [Test]
    public void LogMethod_CanBeOverridden()
    {
        var outputs = new List<string>();
        GitWizardLog.LogMethod = msg =>
        {
            if (msg is not null)
            {
                outputs.Add(msg);
            }
        };

        GitWizardLog.Log("Custom output");

        Assert.That(outputs, Has.Count.EqualTo(1));
        Assert.That(outputs[0], Does.Contain("Custom output"));
    }

    [Test]
    public void LogMethod_LogsDateTimeFormat()
    {
        var output = string.Empty;
        GitWizardLog.LogMethod = msg => output = msg!;

        GitWizardLog.Log("Format test");

        // Should contain timestamp pattern [yyyy-MM-dd|HH:mm:ss.ffff]
        Assert.That(output, Does.Match(@"\[\d{4}-\d{2}-\d{2}\|"));
    }

    [Test]
    public void Log_MultipleMessages_CanBeCaptured()
    {
        var outputs = new List<string>();
        GitWizardLog.LogMethod = msg =>
        {
            if (msg is not null)
            {
                outputs.Add(msg);
            }
        };

        GitWizardLog.Log("First");
        GitWizardLog.Log("Second");
        GitWizardLog.Log("Third");

        Assert.That(outputs, Has.Count.EqualTo(3));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outputs[0], Does.Contain("First"));
            Assert.That(outputs[1], Does.Contain("Second"));
            Assert.That(outputs[2], Does.Contain("Third"));
        }
    }

    [Test]
    public void CloseCurrentLogFile_DoesNotThrow()
    {
        // Should not throw even when no log file is open
        GitWizardLog.CloseCurrentLogFile();
        Assert.Pass();
    }

    [Test]
    public void CloseCurrentLogFile_IsIdempotent()
    {
        // Calling CloseCurrentLogFile multiple times should not throw
        GitWizardLog.CloseCurrentLogFile();
        GitWizardLog.CloseCurrentLogFile();
        GitWizardLog.CloseCurrentLogFile();
        Assert.Pass();
    }
}

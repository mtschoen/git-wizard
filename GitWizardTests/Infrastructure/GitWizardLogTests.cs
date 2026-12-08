using System.Threading.Channels;
using GitWizard;
using GitWizardTests.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace GitWizardTests;

// Logging tests exercise logging sink behavior, silent mode, and failure propagation.
[NonParallelizable]
public class GitWizardLogTests
{
    Action<string?> _originalLogMethod = Console.WriteLine;
    bool _originalSilentMode;
    bool _originalVerboseMode;

    [SetUp]
    public void SetUp()
    {
        _originalLogMethod = GitWizardLog.LogMethod;
        _originalSilentMode = GitWizardLog.SilentMode;
        _originalVerboseMode = GitWizardLog.VerboseMode;
        GitWizardLog.CloseCurrentLogFile();
        GitWizardLog.VerboseMode = false;
        GitWizardLog.SilentMode = false;
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            GitWizardLog.CloseCurrentLogFile();
        }
        catch (ChannelClosedException)
        {
        }
        finally
        {
            GitWizardLog.VerboseMode = _originalVerboseMode;
            GitWizardLog.SilentMode = _originalSilentMode;
            GitWizardLog.LogMethod = _originalLogMethod;
        }
    }

    static async Task CompleteFileWriterAsync()
    {
        var channel = GitWizardLog._logChannel;
        var writerTask = GitWizardLog._writerTask!;
        Assert.That(channel.Writer.TryComplete(), Is.True,
            "Test must own a live channel before completing it.");
        await writerTask.WaitAsync(TestTimeouts.BrokerHangGuard);
        GitWizardLog._logChannel = Channel.CreateBounded<string>(1);
    }

    static async Task<string> ReadLogFilesAsync()
    {
        var files = Directory.GetFiles(GitWizardApi.GetLogFolderPath(), "GitWizardLog_*.log");
        Assert.That(files, Is.Not.Empty, "The real file sink created no log file.");
        var contents = await Task.WhenAll(files.Order(StringComparer.Ordinal)
            .Select(path => File.ReadAllTextAsync(path)));
        return string.Join(Environment.NewLine, contents);
    }

    static InvalidOperationException CaptureNestedException(string token)
    {
        try
        {
            try
            {
                throw new ArgumentException($"inner-{token}");
            }
            catch (ArgumentException inner)
            {
                throw new InvalidOperationException($"outer-{token}", inner);
            }
        }
        catch (InvalidOperationException outer)
        {
            return outer;
        }
    }

    static InvalidOperationException CaptureDeepNestedException(string token)
    {
        try
        {
            try
            {
                try
                {
                    throw new FormatException($"innermost-{token}");
                }
                catch (FormatException innermost)
                {
                    throw new ArgumentException($"middle-{token}", innermost);
                }
            }
            catch (ArgumentException middle)
            {
                throw new InvalidOperationException($"outer-{token}", middle);
            }
        }
        catch (InvalidOperationException outer)
        {
            return outer;
        }
    }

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

    [Test]
    public async Task Log_LogsMessage_ToLogFile()
    {
        var marker = $"ordinary-{Guid.NewGuid():N}";
        GitWizardLog.LogMethod = _ => { };
        GitWizardLog.Log(marker);
        await CompleteFileWriterAsync();
        Assert.That(await ReadLogFilesAsync(), Does.Contain(marker),
            "Ordinary marker missing after writer completion; investigate the sink independently.");
    }

    [Test]
    public async Task Log_FileCreationFailure_WritesDiagnosticOnlyToStderr()
    {
        using var sandbox = new LocalFilesSandbox();
        var originalOut = Console.Out;
        var originalError = Console.Error;
        await using var stdout = new StringWriter();
        await using var stderr = new StringWriter();
        try
        {
            await File.WriteAllTextAsync(GitWizardApi.GetLogFolderPath(), "blocked");
            Console.SetOut(stdout);
            Console.SetError(stderr);
            GitWizardLog.LogMethod = _ => { };

            GitWizardLog.Log("file sink failure");
            await CompleteFileWriterAsync();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(stdout.ToString(), Is.Empty);
                Assert.That(stderr.ToString(), Does.Contain("[GitWizardLog] Failed to create log file:"));
            }
        }
        finally
        {
            GitWizardLog.CloseCurrentLogFile();
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    [TestCase("nested", false)]
    [TestCase("nested", true)]
    [TestCase("deep-nested", false)]
    [TestCase("deep-nested", true)]
    [TestCase("no-context", false)]
    [TestCase("no-context", true)]
    [TestCase("never-thrown", false)]
    [TestCase("never-thrown", true)]
    [TestCase("aggregate", false)]
    [TestCase("aggregate", true)]
    public async Task LogException_PersistsCompleteRecord(string scenario, bool silent)
    {
        var token = Guid.NewGuid().ToString("N");
        var first = CaptureNestedException($"first-{token}");
        var second = CaptureNestedException($"second-{token}");
        var deep = scenario == "deep-nested" ? CaptureDeepNestedException($"deep-{token}") : null;
        Exception exception = scenario switch
        {
            "never-thrown" => new InvalidOperationException($"unthrown-{token}"),
            "aggregate" => new AggregateException($"aggregate-{token}", first, second),
            "deep-nested" => deep!,
            _ => first
        };
        var context = scenario == "no-context" ? null : $"context-{token}";
        var before = $"before-{token}";
        var after = $"after-{token}";
        var suppressed = $"suppressed-{token}";
        var outputs = new List<string?>();
        GitWizardLog.LogMethod = _ => { };
        GitWizardLog.Log(before);
        GitWizardLog.LogMethod = outputs.Add;
        GitWizardLog.SilentMode = silent;
        GitWizardLog.LogException(exception, context);

        var expected = new List<string?>();
        if (silent)
        {
            expected.Add(exception.Message);
        }
        else
        {
            if (context != null)
            {
                Assert.That(outputs[0], Does.Contain($"Error: {context} Exception follows:"));
                expected.Add(outputs[0]);
            }

            for (var current = exception; current != null; current = current.InnerException)
            {
                if (current != exception)
                {
                    expected.Add("Inner exception:");
                }

                expected.Add(current.Message);
                expected.Add(current.StackTrace);
            }
        }
        Assert.That(outputs, Is.EqualTo(expected));
        GitWizardLog.LogMethod = _ => { };
        if (silent)
        {
            GitWizardLog.Log(suppressed);
        }

        GitWizardLog.SilentMode = false;
        GitWizardLog.Log(after);
        await CompleteFileWriterAsync();
        var content = await ReadLogFilesAsync();
        new LogRecordContext(content, before, after, exception, first, second, scenario, context, suppressed).Validate();
    }

    sealed record LogRecordContext(
        string Content,
        string Before,
        string After,
        Exception Exception,
        Exception First,
        Exception Second,
        string Scenario,
        string? Context,
        string? Suppressed)
    {
        public void Validate()
        {
            var start = Content.IndexOf(Before, StringComparison.Ordinal);
            var end = Content.IndexOf(After, StringComparison.Ordinal);
            Assert.That(start, Is.GreaterThanOrEqualTo(0), "Ordinary leading marker missing.");
            var recordStart = start + Before.Length;
            Assert.That(end, Is.GreaterThan(start), "Ordinary trailing marker missing or reordered.");
            var record = Content[recordStart..end];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(record, Does.Contain(Exception.ToString()));
                Assert.That(record, Does.Not.Contain(Suppressed));
            }
            if (Context == null)
            {
                Assert.That(record, Does.Not.Contain("Exception follows:"));
            }
            else
            {
                var header = record.IndexOf($"{Context} Exception follows:", StringComparison.Ordinal);
                Assert.That(header, Is.GreaterThanOrEqualTo(0));
                var exceptionMessageIndex = record.IndexOf(Exception.Message, StringComparison.Ordinal);
                Assert.That(exceptionMessageIndex, Is.GreaterThan(header));
            }
            Exception[] details = Scenario switch
            {
                "aggregate" => [Exception, First, First.InnerException!, Second, Second.InnerException!],
                "never-thrown" => [Exception],
                "deep-nested" => [Exception, Exception.InnerException!, Exception.InnerException!.InnerException!],
                _ => [First, First.InnerException!]
            };
            foreach (var detail in details)
            {
                Assert.That(record, Does.Contain(detail.GetType().FullName));
                Assert.That(record, Does.Contain(detail.Message));
                if (detail.StackTrace == null)
                {
                    continue;
                }

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(detail.StackTrace, Does.Contain(nameof(CaptureNestedException))
                        .Or.Contain(nameof(CaptureDeepNestedException)));
                    Assert.That(record, Does.Contain(detail.StackTrace));
                }
            }
            switch (Scenario)
            {
                case "never-thrown":
                    Assert.That(Exception.StackTrace, Is.Null);
                    break;
                case "deep-nested":
                    Assert.That(Exception.StackTrace, Is.Not.Null);
                    Assert.That(Exception.InnerException!.StackTrace, Is.Not.Null);
                    Assert.That(Exception.InnerException!.InnerException!.StackTrace, Is.Not.Null);
                    break;
                default:
                    Assert.That(First.StackTrace, Is.Not.Null);
                    Assert.That(First.InnerException!.StackTrace, Is.Not.Null);
                    if (Scenario == "aggregate")
                    {
                        Assert.That(Second.StackTrace, Is.Not.Null);
                        var innerSecond = Second.InnerException;
                        Assert.That(innerSecond!.StackTrace, Is.Not.Null);
                    }
                    break;
            }
        }
    }

    [Test]
    public async Task LogException_CallbackLogging_DoesNotSplitFileRecord()
    {
        var token = Guid.NewGuid().ToString("N");
        var context = $"context-{token}";
        var marker = $"intervening-{token}";
        var exception = CaptureNestedException(token);
        GitWizardLog.LogMethod = text =>
        {
            if (text == exception.Message)
            {
                GitWizardLog.Log(marker);
            }
        };
        GitWizardLog.LogException(exception, context);
        await CompleteFileWriterAsync();
        var content = await ReadLogFilesAsync();
        var header = content.IndexOf($"{context} Exception follows:", StringComparison.Ordinal);
        var end = content.IndexOf(marker, StringComparison.Ordinal);
        Assert.That(end, Is.GreaterThanOrEqualTo(0), "Intervening ordinary marker missing.");
        var exceptionContextFound = header >= 0;
        Assert.That(exceptionContextFound, Is.True, "Exception context missing.");
        var recordEndsAfterHeader = end > header;
        Assert.That(recordEndsAfterHeader, Is.True);
        var exceptionRecord = content[header..end];
        Assert.That(exceptionRecord, Does.Contain(exception.ToString()));
    }

    [Test]
    public async Task CleanLogFolder_DeletesOnlyFilesOlderThanThirtyDays()
    {
        using var sandbox = new LocalFilesSandbox();
        var logFolder = GitWizardApi.GetLogFolderPath();
        Directory.CreateDirectory(logFolder);
        var clock = new FakeTimeProvider(FixedTime.Offset);
        var now = clock.GetUtcNow().UtcDateTime;

        var oldFile = Path.Combine(logFolder, "old.log");
        await File.WriteAllTextAsync(oldFile, "old content");
        File.SetCreationTimeUtc(oldFile, now.AddDays(-31));

        var newFile = Path.Combine(logFolder, "new.log");
        await File.WriteAllTextAsync(newFile, "new content");
        File.SetCreationTimeUtc(newFile, now.AddDays(-30));

        GitWizardLog.CleanLogFolder(clock);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(oldFile), Is.False);
            Assert.That(File.Exists(newFile), Is.True);
        }
    }
}

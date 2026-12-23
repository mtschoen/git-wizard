using GitWizard;
using GitWizardTests.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace GitWizardTests;

// Records persisted by the log file sink, and log folder cleanup.
[NonParallelizable]
public class GitWizardLogFileSinkTests : GitWizardLogFixture
{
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
            await File.WriteAllTextAsync(LocalFiles.GetLogFolderPath(), "blocked");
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
        var logFolder = LocalFiles.GetLogFolderPath();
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

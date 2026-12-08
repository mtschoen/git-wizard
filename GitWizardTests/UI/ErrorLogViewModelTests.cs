using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;
using Microsoft.Extensions.Time.Testing;

namespace GitWizardTests;

/// <summary>
/// Covers the framework-agnostic error log: newest-first ordering, the bounded capacity that
/// keeps it from growing unbounded across a long-running session, Count/PropertyChanged, and Clear.
/// </summary>
public class ErrorLogViewModelTests
{
    [Test]
    public void AddError_InsertsNewestFirst()
    {
        var log = new ErrorLogViewModel();

        log.AddError("first");
        log.AddError("second");

        Assert.That(log.Entries.Select(e => e.Message), Is.EqualTo(["second", "first"]));
    }

    [Test]
    public void AddError_RecordsRepositoryPathAndTimestamp()
    {
        var clock = new FakeTimeProvider(FixedTime.Offset);
        var log = new ErrorLogViewModel(clock);

        log.AddError("boom", "/repos/alpha");

        var entry = log.Entries.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entry.Message, Is.EqualTo("boom"));
            Assert.That(entry.RepositoryPath, Is.EqualTo("/repos/alpha"));
            Assert.That(entry.Timestamp, Is.EqualTo(clock.GetLocalNow().DateTime));
            Assert.That(entry.DisplayText, Does.Contain("/repos/alpha"));
            Assert.That(entry.DisplayText, Does.Contain("boom"));
        }
    }

    [Test]
    public void AddError_NoRepositoryPath_DisplayTextOmitsIt()
    {
        var log = new ErrorLogViewModel();

        log.AddError("dialog failed");

        var displayText = log.Entries.Single().DisplayText;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(displayText, Does.EndWith("dialog failed"));
            Assert.That(displayText, Does.Not.Contain("null"));
        }
    }

    [Test]
    public void AddError_BeyondMaxEntries_DropsOldest()
    {
        var log = new ErrorLogViewModel();

        for (var i = 0; i < ErrorLogViewModel.MaxEntries + 10; i++)
        {
            log.AddError($"error-{i}");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(log.Entries, Has.Count.EqualTo(ErrorLogViewModel.MaxEntries));
            Assert.That(log.Entries[0].Message, Is.EqualTo($"error-{ErrorLogViewModel.MaxEntries + 9}"),
                "Newest entry must survive trimming.");
            Assert.That(log.Entries.Select(e => e.Message), Does.Not.Contain("error-0"),
                "Oldest entries beyond the cap must be dropped.");
        }
    }

    [Test]
    public void Count_ReflectsEntryCountAndRaisesPropertyChanged()
    {
        var log = new ErrorLogViewModel();
        var raisedProperties = new List<string?>();
        log.PropertyChanged += (_, args) => raisedProperties.Add(args.PropertyName);

        log.AddError("one");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(log.Count, Is.EqualTo(1));
            Assert.That(raisedProperties, Does.Contain(nameof(ErrorLogViewModel.Count)));
        }
    }

    [Test]
    public void Clear_EmptiesTheLog()
    {
        var log = new ErrorLogViewModel();
        log.AddError("one");
        log.AddError("two");

        log.Clear();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(log.Entries, Is.Empty);
            Assert.That(log.Count, Is.Zero);
        }
    }

    [TestCase(null)]
    [TestCase("C:/repos/alpha")]
    public void PostError_PublishesOnlyWhenDispatcherRuns(string? repositoryPath)
    {
        var dispatcher = new QueuedUiDispatcher();
        var log = new ErrorLogViewModel();
        var raisedProperties = new List<string?>();
        log.PropertyChanged += (_, arguments) => raisedProperties.Add(arguments.PropertyName);

        log.PostError(dispatcher, "refresh failed", repositoryPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(log.Entries, Is.Empty);
            Assert.That(raisedProperties, Is.Empty);
        }
        dispatcher.Drain();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(log.Count, Is.EqualTo(1));
            Assert.That(log.Entries.Single().Message, Is.EqualTo("refresh failed"));
            Assert.That(log.Entries.Single().RepositoryPath, Is.EqualTo(repositoryPath));
            Assert.That(raisedProperties, Does.Contain(nameof(ErrorLogViewModel.Count)));
        }
    }
}

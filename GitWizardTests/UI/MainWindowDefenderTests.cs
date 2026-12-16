using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using GitWizard;
using GitWizardUI.ViewModels;
using GitWizardUI.Views;

namespace GitWizardTests.UI;

[NonParallelizable]
public class MainWindowDefenderTests
{
    [TearDown]
    public void TearDown() => WindowsDefender.ResetToDefaults();

    [AvaloniaTest]
    public async Task DefenderButton_IsHiddenImmediatelyAfterConstruction()
    {
        var dialogs = new StubUserDialogs();
        await using var window = new MainWindow(() => true, () => true, dialogs);

        var button = window.FindControl<Button>("DefenderButton");
        Assert.That(button, Is.Not.Null);
        Assert.That(button!.IsVisible, Is.False);
    }

    [AvaloniaTest]
    public async Task DefenderAvailabilityCheck_WhenActive_ProbesOffUiThreadRevealsButtonAndConfiguresOffUiThread()
    {
        var uiThreadId = Environment.CurrentManagedThreadId;
        var probeThreadIds = new List<int>();
        var addThreadId = -1;
        var dialogs = new StubUserDialogs();
        await using var window = new MainWindow(
            () =>
            {
                probeThreadIds.Add(Environment.CurrentManagedThreadId);
                return true;
            },
            () =>
            {
                addThreadId = Environment.CurrentManagedThreadId;
                return true;
            },
            dialogs);

        var button = window.FindControl<Button>("DefenderButton")!;
        window.StartDefenderAvailabilityCheck();
        await window.DefenderAvailabilityWork!;
        Dispatcher.UIThread.RunJobs();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(probeThreadIds, Has.Count.EqualTo(1));
            Assert.That(probeThreadIds[0], Is.Not.EqualTo(uiThreadId));
            Assert.That(button.IsVisible, Is.True);
        }

        await window.ConfigureWindowsDefenderAsync();
        Dispatcher.UIThread.RunJobs();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(addThreadId, Is.Not.EqualTo(-1));
            Assert.That(addThreadId, Is.Not.EqualTo(uiThreadId));
            Assert.That(dialogs.AlertCalls, Has.Count.EqualTo(1));
            Assert.That(dialogs.AlertCalls[0].Title, Is.EqualTo("Defender Exclusions Added"));
            Assert.That(dialogs.AlertCalls[0].Message, Is.EqualTo(WindowsDefender.ExclusionsAddedMessage));
        }
    }

    [AvaloniaTest]
    public async Task DefenderAvailabilityCheck_WhenNotActive_KeepsButtonHiddenAndRefusesDirectConfigure()
    {
        var uiThreadId = Environment.CurrentManagedThreadId;
        var probeThreadId = -1;
        var addCalled = false;
        var dialogs = new StubUserDialogs();
        await using var window = new MainWindow(
            () =>
            {
                probeThreadId = Environment.CurrentManagedThreadId;
                return false;
            },
            () =>
            {
                addCalled = true;
                return true;
            },
            dialogs);

        var button = window.FindControl<Button>("DefenderButton")!;
        var viewModel = (MainViewModel)window.DataContext!;
        window.StartDefenderAvailabilityCheck();
        await window.DefenderAvailabilityWork!;
        Dispatcher.UIThread.RunJobs();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(probeThreadId, Is.Not.EqualTo(-1));
            Assert.That(probeThreadId, Is.Not.EqualTo(uiThreadId));
            Assert.That(button.IsVisible, Is.False);
            Assert.That(addCalled, Is.False);
        }

        button.IsVisible = true;
        await window.ConfigureWindowsDefenderAsync();
        Dispatcher.UIThread.RunJobs();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(button.IsVisible, Is.False);
            Assert.That(addCalled, Is.False);
            Assert.That(dialogs.AlertCalls, Has.Count.EqualTo(1));
            Assert.That(dialogs.AlertCalls[0].Title, Is.EqualTo("Defender Setup Unavailable"));
            Assert.That(dialogs.AlertCalls[0].Message, Is.EqualTo(WindowsDefender.UnavailableMessage));
            Assert.That(viewModel.ErrorLog.Entries.Any(entry => entry.Message == WindowsDefender.UnavailableMessage), Is.True);
        }
    }

    [AvaloniaTest]
    public async Task DefenderAvailabilityCheck_WhenProbeThrowsOrPowerShellFails_KeepsButtonHidden()
    {
        var addCalled = false;
        var dialogs = new StubUserDialogs();
        await using (var throwingWindow = new MainWindow(
            () => throw new InvalidOperationException("probe boom"),
            () =>
            {
                addCalled = true;
                return true;
            },
            dialogs))
        {
            throwingWindow.StartDefenderAvailabilityCheck();
            await throwingWindow.DefenderAvailabilityWork!;
            Dispatcher.UIThread.RunJobs();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(throwingWindow.FindControl<Button>("DefenderButton")!.IsVisible, Is.False);
                Assert.That(addCalled, Is.False);
            }
        }

        WindowsDefender._isWindows = () => true;
        WindowsDefender._runPowerShellCapture = _ => (-1, string.Empty);

        await using var failedQueryWindow = new MainWindow(
            WindowsDefender.IsActive,
            () =>
            {
                addCalled = true;
                return true;
            },
            dialogs);

        failedQueryWindow.StartDefenderAvailabilityCheck();
        await failedQueryWindow.DefenderAvailabilityWork!;
        Dispatcher.UIThread.RunJobs();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failedQueryWindow.FindControl<Button>("DefenderButton")!.IsVisible, Is.False);
            Assert.That(addCalled, Is.False);
        }
    }

    [AvaloniaTest]
    public async Task DefenderAvailabilityCheck_DisposedBeforeProbeCompletes_LeavesButtonHiddenWithoutError()
    {
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialogs = new StubUserDialogs();
        var window = new MainWindow(
            () =>
            {
                probeEntered.SetResult();
                releaseProbe.Task.GetAwaiter().GetResult();
                return true;
            },
            () => true,
            dialogs);

        var button = window.FindControl<Button>("DefenderButton")!;
        window.StartDefenderAvailabilityCheck();
        await probeEntered.Task;

        await window.DisposeAsync();
        releaseProbe.SetResult();

        await window.DefenderAvailabilityWork!;
        Dispatcher.UIThread.RunJobs();

        Assert.That(button.IsVisible, Is.False);
    }
}

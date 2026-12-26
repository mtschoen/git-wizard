using System.Runtime.InteropServices;
using GitWizard.Watch.Linux;
using GitWizardTests.TestSupport;
using GitWizardUI.ViewModels;

namespace GitWizardTests.UI;

// Live watch tests are split by concern because the combined fixture exceeds 500 lines.
// Covers LiveWatchViewModel.cs and StatusHeaderViewModel.cs (CanToggleLive and header state).
[NonParallelizable]
public class MainViewModelLiveCapabilityTests
{
    static MainViewModel NewViewModel()
        => TestViewModels.Create();

    [Test]
    public async Task CapabilityProbe_ReadOnUnsupportedPlatform_DoesNotEnableLiveOrChangeTooltip()
    {
        await using var viewModel = new MainViewModel(new StubUiDispatcher(), new StubUserDialogs(), new StubClipboardService());
        var liveWatch = viewModel.LiveWatch;
        liveWatch.IsPlatform = platform => platform == OSPlatform.OSX;

        var probe = liveWatch.CapabilityProbe;
        var capability = probe();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(capability.IsSupported, Is.False);
            Assert.That(liveWatch.CanToggleLive, Is.False);
            Assert.That(liveWatch.LiveTooltip, Is.EqualTo("Live mode currently requires Windows or Linux."));
        }

        await liveWatch.ToggleLiveAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(liveWatch.IsLive, Is.False);
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("Live watch unavailable: Live mode currently requires Windows or Linux."));
        }
    }

    [Test]
    public async Task CapabilityProbe_ReadOnWindows_KeepsLiveAvailable()
    {
        await using var viewModel = new MainViewModel(new StubUiDispatcher(), new StubUserDialogs(), new StubClipboardService());
        var liveWatch = viewModel.LiveWatch;
        liveWatch.IsPlatform = platform => platform == OSPlatform.Windows;

        var capability = liveWatch.CapabilityProbe();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(capability.Status, Is.EqualTo(FanotifyCapabilityStatus.Available));
            Assert.That(liveWatch.CanToggleLive, Is.True);
            Assert.That(liveWatch.LiveTooltip, Is.EqualTo("Start or stop live repository monitoring (requires elevation when starting)"));
        }
    }

    [Test]
    public void IsLive_DefaultsFalse_AndToggleLiveIsAllowed()
    {
        var viewModel = NewViewModel();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.IsLive, Is.False);
            Assert.That(viewModel.LiveWatch.CanToggleLive, Is.True);
        }
    }

    [Test]
    public void CanToggleLive_FalseWhileRefreshing_TrueWhileLive()
    {
        var viewModel = NewViewModel();
        viewModel.LiveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.Available, 0);
        var changes = new List<string?>();
        viewModel.LiveWatch.PropertyChanged += (_, arguments) => changes.Add(arguments.PropertyName);
        viewModel.Refresh.IsRefreshing = true;
        viewModel.Refresh.IsRefreshing = true;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.CanToggleLive, Is.False);
            Assert.That(changes, Is.EqualTo([
                nameof(LiveWatchViewModel.CanToggleLive), nameof(LiveWatchViewModel.LiveTooltip)
            ]));
        }
        changes.Clear();
        viewModel.Refresh.IsRefreshing = false;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.CanToggleLive, Is.True);
            Assert.That(changes, Is.EqualTo([
                nameof(LiveWatchViewModel.CanToggleLive), nameof(LiveWatchViewModel.LiveTooltip)
            ]));
        }
        viewModel.LiveWatch.IsLive = true;
        viewModel.Refresh.IsRefreshing = true;
        Assert.That(viewModel.LiveWatch.CanToggleLive, Is.True, "Stopping remains available during refresh.");
    }

    [Test]
    public async Task ToggleLiveAsync_WhileRefreshing_IsNoOpAndDoesNotChangeHeader()
    {
        var viewModel = NewViewModel();
        viewModel.Refresh.IsRefreshing = true;
        viewModel.StatusHeader.ShowRefreshMessage("Refreshing repositories...");

        await viewModel.LiveWatch.ToggleLiveAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.IsLive, Is.False);
            Assert.That(viewModel.LiveWatch.IsLiveStarting, Is.False);
            Assert.That(viewModel.StatusHeader.HeaderText, Is.EqualTo("Refreshing repositories..."));
        }
    }

    [Test]
    public async Task CanToggleLive_UnsupportedKernel_IsFalse_AndTooltipSurfacesReason()
    {
        var viewModel = NewViewModel();
        viewModel.LiveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.UnsupportedKernel, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.CanToggleLive, Is.False);
            Assert.That(viewModel.LiveWatch.LiveTooltip, Does.Contain("kernel 5.9"));
        }

        await viewModel.LiveWatch.ToggleLiveAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.IsLive, Is.False);
            Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("Live watch unavailable"));
            Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("kernel 5.9"));
        }
    }

    [Test]
    public async Task CanToggleLive_UnsupportedFileSystem_IsFalse_AndTooltipSurfacesReason()
    {
        var viewModel = NewViewModel();
        viewModel.LiveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.UnsupportedFileSystem, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.CanToggleLive, Is.False);
            Assert.That(viewModel.LiveWatch.LiveTooltip, Does.Contain("unsupported on this filesystem"));
        }

        await viewModel.LiveWatch.ToggleLiveAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.IsLive, Is.False);
            Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("Live watch unavailable"));
            Assert.That(viewModel.StatusHeader.HeaderText, Does.Contain("unsupported on this filesystem"));
        }
    }

    [Test]
    public async Task CanToggleLive_Available_IsTrue_AndTooltipIsDefault()
    {
        await using var viewModel = new MainViewModel(new StubUiDispatcher(), new StubUserDialogs(), new StubClipboardService());
        var liveWatch = viewModel.LiveWatch;
        liveWatch.IsPlatform = platform => platform == OSPlatform.OSX;
        liveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.Available, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(liveWatch.CanToggleLive, Is.True);
            Assert.That(liveWatch.LiveTooltip, Is.EqualTo("Start or stop live repository monitoring (requires elevation when starting)"));
        }
    }

    [Test]
    public void CanToggleLive_RequiresElevation_IsTrue_AndTooltipIsDefault()
    {
        var viewModel = NewViewModel();
        viewModel.LiveWatch.CapabilityProbe = () => new FanotifyCapabilityResult(FanotifyCapabilityStatus.RequiresElevation, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(viewModel.LiveWatch.CanToggleLive, Is.True);
            Assert.That(viewModel.LiveWatch.LiveTooltip, Is.EqualTo("Start or stop live repository monitoring (requires elevation when starting)"));
        }
    }
}

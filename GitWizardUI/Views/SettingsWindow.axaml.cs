using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using GitWizardUI.Services;
using GitWizardUI.ViewModels;
using GitWizardUI.ViewModels.Services;

namespace GitWizardUI.Views;

public partial class SettingsWindow : Window
{
    readonly SettingsViewModel _viewModel;
    readonly LiveWatchViewModel? _designTimeLiveWatch;

    // Avalonia's runtime XAML loader and the previewer need a public parameterless constructor
    // (AVLN3001 otherwise). Only they use it: it gives the window an inert LiveWatchViewModel built
    // without a clipboard, which the window disposes when it closes. The application opens the
    // window through the constructor below, passing the main window's LiveWatchViewModel.
    public SettingsWindow()
    {
        _designTimeLiveWatch = CreateDesignTimeLiveWatch();
        _viewModel = Initialize(_designTimeLiveWatch);
    }

    public SettingsWindow(LiveWatchViewModel liveWatch) => _viewModel = Initialize(liveWatch);

    SettingsViewModel Initialize(LiveWatchViewModel liveWatch)
    {
        InitializeComponent();
        Icon = IconLoader.Load();
        var viewModel = new SettingsViewModel(new AvaloniaFolderPicker(), liveWatch, new AvaloniaUiDispatcher());
        DataContext = viewModel;
        return viewModel;
    }

    static LiveWatchViewModel CreateDesignTimeLiveWatch()
    {
        var dispatcher = new AvaloniaUiDispatcher();
        var statusHeader = new StatusHeaderViewModel();
        var errorLog = new ErrorLogViewModel();
        var preparedDiscoveryIndex = new PreparedDiscoveryIndexStore();
        var repositoryList = new RepositoryListViewModel(dispatcher, statusHeader, errorLog);
        var refresh = new RefreshCoordinator(dispatcher, TimeProvider.System, repositoryList, statusHeader,
            preparedDiscoveryIndex, errorLog);
        return new LiveWatchViewModel(new UiEnvironment(dispatcher, TimeProvider.System), repositoryList, refresh,
            statusHeader, preparedDiscoveryIndex, errorLog);
    }

    protected override void OnClosed(EventArgs e)
    {
        _viewModel.CloseJournalWarnings();
        if (_designTimeLiveWatch is not null)
        {
            _ = _designTimeLiveWatch.DisposeAsync().AsTask().RunAndLogFaults("Disposing the design-time live watch");
        }

        base.OnClosed(e);
    }

    void EnlargeJournal_Click(object? sender, RoutedEventArgs eventArguments)
    {
        if (sender is Button { DataContext: JournalWarningViewModel warning })
        {
            _ = _viewModel.EnlargeJournalAsync(warning).RunAndLogFaults("Enlarging the change journal");
        }
    }

    void EnlargeJournalAboveRecommended_Click(object? sender, RoutedEventArgs eventArguments)
    {
        if (sender is Button { DataContext: JournalWarningViewModel warning })
        {
            _ = _viewModel.EnlargeJournalAsync(warning, allowAboveMaximumRecommendedSize: true)
                .RunAndLogFaults("Enlarging the change journal above the recommended maximum");
        }
    }

    void IgnoreJournalWarning_Click(object? sender, RoutedEventArgs eventArguments)
    {
        if (sender is Button { DataContext: JournalWarningViewModel warning })
        {
            _ = _viewModel.IgnoreJournalWarningAsync(warning).RunAndLogFaults("Ignoring the journal warning");
        }
    }

    void RescanCapacityWarning_Click(object? sender, RoutedEventArgs eventArguments)
    {
        if (sender is Button { DataContext: CapacityWarningViewModel warning })
        {
            _ = _viewModel.RescanCapacityWarningAsync(warning).RunAndLogFaults("Rescanning a drive's index");
        }
    }

    void AddSearchPath_Click(object? sender, RoutedEventArgs e)
        => _ = _viewModel.AddSearchPathAsync().RunAndLogFaults("Adding a search path");

    void RemoveSearchPath_Click(object? sender, RoutedEventArgs e)
        => _viewModel.RemoveSelectedSearchPath();

    void AddIgnoredPath_Click(object? sender, RoutedEventArgs e)
        => _ = _viewModel.AddIgnoredPathAsync().RunAndLogFaults("Adding an ignored path");

    void RemoveIgnoredPath_Click(object? sender, RoutedEventArgs e)
        => _viewModel.RemoveSelectedIgnoredPath();

    // The bound TextBox has already written NewSearch/IgnoredPath by the time the click fires.
    void AddTypedSearchPath_Click(object? sender, RoutedEventArgs e)
        => _viewModel.AddSearchPath();

    void AddTypedIgnoredPath_Click(object? sender, RoutedEventArgs e)
        => _viewModel.AddIgnoredPath();

    // Enter in the typed-path boxes adds the path, same as the row's Add button.
    // Two-way binding has already written NewSearch/IgnoredPath by the time KeyDown fires.
    void SearchPath_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        _viewModel.AddSearchPath();
        e.Handled = true;
    }

    void IgnoredPath_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        _viewModel.AddIgnoredPath();
        e.Handled = true;
    }

    void ResetToDefaults_Click(object? sender, RoutedEventArgs e)
        => _viewModel.ResetToDefaults();
}

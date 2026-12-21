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
    readonly DesignTimeLiveWatch? _designTimeLiveWatch;

    // Avalonia's runtime XAML loader and the previewer need a public parameterless constructor
    // (AVLN3001 otherwise). Only they use it: it gives the window an inert LiveWatchViewModel built
    // without a clipboard, which the window disposes when it closes. The application opens the
    // window through the constructor below, passing the main window's LiveWatchViewModel.
    public SettingsWindow()
    {
        _designTimeLiveWatch = DesignTimeLiveWatch.Create();
        _viewModel = Initialize(_designTimeLiveWatch.LiveWatch);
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

    // Owns every disposable the inert design-time LiveWatchViewModel is built from, because the view
    // model disposes neither the repository list nor the prepared discovery index it is handed.
    sealed class DesignTimeLiveWatch : IAsyncDisposable
    {
        readonly RepositoryListViewModel _repositoryList;
        readonly PreparedDiscoveryIndexStore _preparedDiscoveryIndex = new();

        public static DesignTimeLiveWatch Create() => new();

        DesignTimeLiveWatch()
        {
            var dispatcher = new AvaloniaUiDispatcher();
            var statusHeader = new StatusHeaderViewModel();
            var errorLog = new ErrorLogViewModel();
            _repositoryList = new RepositoryListViewModel(dispatcher, statusHeader, errorLog, TimeProvider.System);
            var refresh = new RefreshCoordinator(dispatcher, TimeProvider.System, _repositoryList, statusHeader,
                _preparedDiscoveryIndex, errorLog);
            LiveWatch = new LiveWatchViewModel(new UiEnvironment(dispatcher, TimeProvider.System), _repositoryList,
                refresh, statusHeader, _preparedDiscoveryIndex, errorLog);
        }

        public LiveWatchViewModel LiveWatch { get; }

        public async ValueTask DisposeAsync()
        {
            await LiveWatch.DisposeAsync().ConfigureAwait(false);
            await _preparedDiscoveryIndex.DisposeAsync().ConfigureAwait(false);
            _repositoryList.Dispose();
        }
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
        => _ = _viewModel.RemoveSelectedSearchPathAsync().RunAndLogFaults("Removing a search path");

    void AddIgnoredPath_Click(object? sender, RoutedEventArgs e)
        => _ = _viewModel.AddIgnoredPathAsync().RunAndLogFaults("Adding an ignored path");

    void RemoveIgnoredPath_Click(object? sender, RoutedEventArgs e)
        => _ = _viewModel.RemoveSelectedIgnoredPathAsync().RunAndLogFaults("Removing an ignored path");

    // The bound TextBox has already written NewSearch/IgnoredPath by the time the click fires.
    void AddTypedSearchPath_Click(object? sender, RoutedEventArgs e)
        => _ = _viewModel.AddTypedSearchPathAsync().RunAndLogFaults("Adding a search path");

    void AddTypedIgnoredPath_Click(object? sender, RoutedEventArgs e)
        => _ = _viewModel.AddTypedIgnoredPathAsync().RunAndLogFaults("Adding an ignored path");

    // Enter in the typed-path boxes adds the path, same as the row's Add button.
    // Two-way binding has already written NewSearch/IgnoredPath by the time KeyDown fires.
    void SearchPath_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        AddTypedSearchPath_Click(sender, e);
        e.Handled = true;
    }

    void IgnoredPath_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
        {
            return;
        }

        AddTypedIgnoredPath_Click(sender, e);
        e.Handled = true;
    }

    void ResetToDefaults_Click(object? sender, RoutedEventArgs e)
        => _ = _viewModel.ResetToDefaultsAsync().RunAndLogFaults("Resetting settings");
}

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using GitWizard;
using GitWizardUI.Services;
using GitWizardUI.ViewModels.Services;

namespace GitWizardUI.ViewModels;

public sealed partial class SettingsViewModel : INotifyPropertyChanged
{
    readonly IFolderPicker _folderPicker;
    readonly GitWizardConfiguration _configuration;
    string? _saveError;
    int _saveVersion;

    public ObservableCollection<string> SearchPaths { get; } = [];
    public ObservableCollection<string> IgnoredPaths { get; } = [];
    public string? SaveError => _saveError;

    public string NewSearchPath
    {
        get;
        set
        {
            field = value;
            OnPropertyChanged();
        }
    } = string.Empty;

    public string NewIgnoredPath
    {
        get;
        set
        {
            field = value;
            OnPropertyChanged();
        }
    } = string.Empty;

    public string? SelectedSearchPath
    {
        get;
        set { field = value; OnPropertyChanged(); }
    }

    public string? SelectedIgnoredPath
    {
        get;
        set { field = value; OnPropertyChanged(); }
    }

    string _forkPath;
    public string ForkPath
    {
        get => _forkPath;
        set
        {
            _forkPath = value;
            OnPropertyChanged();
            Save();
        }
    }

    bool _skipHiddenDirectories;
    public bool SkipHiddenDirectories
    {
        get => _skipHiddenDirectories;
        set
        {
            _skipHiddenDirectories = value;
            OnPropertyChanged();
            Save();
        }
    }

    bool _includeTempDirectories;
    public bool IncludeTempDirectories
    {
        get => _includeTempDirectories;
        set
        {
            _includeTempDirectories = value;
            OnPropertyChanged();
            Save();
        }
    }

    public SettingsViewModel(IFolderPicker folderPicker, LiveWatchViewModel liveWatch, IUiDispatcher dispatcher)
    {
        _folderPicker = folderPicker;
        _liveWatch = liveWatch;
        _journalDispatcher = dispatcher;
        _configuration = GitWizardConfiguration.GetGlobalConfiguration();

        JournalWarnings = liveWatch.JournalWarnings;
        CapacityWarnings = liveWatch.CapacityWarnings;

        foreach (var path in _configuration.SearchPaths)
        {
            SearchPaths.Add(path);
        }

        foreach (var path in _configuration.IgnoredPaths)
        {
            IgnoredPaths.Add(path);
        }

        _forkPath = _configuration.ForkPath ?? string.Empty;
        // null in config means "include" (the default), so show unchecked in UI.
        _skipHiddenDirectories = _configuration.SkipHiddenDirectories == true;
        // null in config means "excluded" (the default), so show unchecked in UI.
        _includeTempDirectories = _configuration.IncludeTempDirectories == true;
    }

    public Task AddTypedSearchPathAsync()
    {
        if (string.IsNullOrWhiteSpace(NewSearchPath) || SearchPaths.Contains(NewSearchPath))
        {
            return Task.CompletedTask;
        }

        SearchPaths.Add(NewSearchPath);
        NewSearchPath = string.Empty;
        return SaveAsync();
    }

    public Task AddTypedIgnoredPathAsync()
    {
        if (string.IsNullOrWhiteSpace(NewIgnoredPath) || IgnoredPaths.Contains(NewIgnoredPath))
        {
            return Task.CompletedTask;
        }

        IgnoredPaths.Add(NewIgnoredPath);
        NewIgnoredPath = string.Empty;
        return SaveAsync();
    }

    public async Task AddSearchPathAsync()
    {
        var path = await _folderPicker.PickFolderAsync();
        if (path is null || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!SearchPaths.Contains(path))
        {
            SearchPaths.Add(path);
            await SaveAsync();
        }
    }

    public Task RemoveSelectedSearchPathAsync()
    {
        if (SelectedSearchPath is null)
        {
            return Task.CompletedTask;
        }

        SearchPaths.Remove(SelectedSearchPath);
        return SaveAsync();
    }

    public async Task AddIgnoredPathAsync()
    {
        var path = await _folderPicker.PickFolderAsync();
        if (path is null || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        if (!IgnoredPaths.Contains(path))
        {
            IgnoredPaths.Add(path);
            await SaveAsync();
        }
    }

    public Task RemoveSelectedIgnoredPathAsync()
    {
        if (SelectedIgnoredPath is null)
        {
            return Task.CompletedTask;
        }

        IgnoredPaths.Remove(SelectedIgnoredPath);
        return SaveAsync();
    }

    void Save() => _ = SaveAsync().RunAndLogFaults("Saving settings");

    public async Task SaveAsync()
    {
        _configuration.SearchPaths.Clear();
        _configuration.SearchPaths.UnionWith(SearchPaths);

        _configuration.IgnoredPaths.Clear();
        _configuration.IgnoredPaths.UnionWith(IgnoredPaths);

        _configuration.ForkPath = string.IsNullOrWhiteSpace(ForkPath) ? null : ForkPath;
        _configuration.SkipHiddenDirectories = SkipHiddenDirectories;
        _configuration.IncludeTempDirectories = IncludeTempDirectories;

        var version = ++_saveVersion;
        string? failure = null;
        try
        {
            await _configuration.SaveAsync(GitWizardConfiguration.GetGlobalConfigurationPath()).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, "Saving settings failed.");
            failure = "Failed: Could not save settings. Check the log for details.";
        }

        await _journalDispatcher.InvokeAsync(() =>
        {
            if (version == _saveVersion && _saveError != failure)
            {
                _saveError = failure;
                OnPropertyChanged(nameof(SaveError));
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Resets search paths, ignored paths, the fork path, and the hidden-directory skip flag to
    /// their first-run clean defaults (<see cref="GitWizardConfiguration.CreateDefaultConfiguration"/>)
    /// and saves immediately.
    /// </summary>
    public Task ResetToDefaultsAsync()
    {
        var defaults = GitWizardConfiguration.CreateDefaultConfiguration();

        SearchPaths.Clear();
        foreach (var path in defaults.SearchPaths)
        {
            SearchPaths.Add(path);
        }

        IgnoredPaths.Clear();
        foreach (var path in defaults.IgnoredPaths)
        {
            IgnoredPaths.Add(path);
        }

        // Set the backing field directly rather than the ForkPath property: the property setter
        // calls Save() itself, which would save once here and again below.
        _forkPath = string.Empty;
        OnPropertyChanged(nameof(ForkPath));
        _skipHiddenDirectories = defaults.SkipHiddenDirectories == true;
        OnPropertyChanged(nameof(SkipHiddenDirectories));
        _includeTempDirectories = defaults.IncludeTempDirectories == true;
        OnPropertyChanged(nameof(IncludeTempDirectories));

        return SaveAsync();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

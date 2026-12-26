using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GitWizard;

public class GitWizardConfiguration
{
    static GitWizardConfiguration? _globalConfiguration;
    static readonly Lock ConfigurationLock = new();
    readonly Lock _saveLock = new();
    Task _lastSave = Task.CompletedTask;

    public static Task<string> ReadGlobalUserEmailAsync() => GitCli.ReadGlobalUserEmailAsync();

    internal static void ResetGlobalConfiguration()
    {
        lock (ConfigurationLock)
        {
            _globalConfiguration = null;
        }
    }

    // Cached options reused across serialization (CA1869: avoid allocating a new
    // JsonSerializerOptions per call).
    static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        WriteIndented = true
    };

    // Ordinal, never culture-aware; see GitWizardReport.SearchPaths.
    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public SortedSet<string> SearchPaths { get; set; } = new(StringComparer.Ordinal);

    [JsonObjectCreationHandling(JsonObjectCreationHandling.Populate)]
    public SortedSet<string> IgnoredPaths { get; init; } = new(StringComparer.Ordinal);

    [JsonPropertyName("ignoredJournalWarnings")]
    public SortedSet<ulong> IgnoredJournalWarnings { get; init; } = [];

    /// <summary>
    /// Whether to skip directories whose last path segment starts with '.' during
    /// repository discovery. <c>null</c> (the default) includes them in the scan;
    /// set to <c>true</c> to skip hidden directories.
    /// </summary>
    [JsonPropertyName("skipHiddenDirectories")]
    public bool? SkipHiddenDirectories { get; set; }

    /// <summary>
    /// Whether discovery and Live include temp directories as repository locations: every
    /// profile's <c>AppData\Local\Temp</c> on Windows, the process's %TEMP%/%TMP%, and
    /// <c>/tmp</c> plus $TMPDIR elsewhere. <c>null</c> (the default) excludes them. Explicit
    /// <see cref="IgnoredPaths"/> always apply regardless of this setting.
    /// </summary>
    [JsonPropertyName("includeTempDirectories")]
    public bool? IncludeTempDirectories { get; set; }

    /// <summary>
    /// Full path to the Fork executable. Null means use the default location.
    /// </summary>
    [JsonPropertyName("forkPath")]
    public string? ForkPath { get; set; }

    public static string GetGlobalConfigurationPath()
    {
        return Path.Combine(LocalFiles.GetLocalFilesPath(), "config.json");
    }

    public static GitWizardConfiguration GetGlobalConfiguration()
    {
        lock (ConfigurationLock)
        {
            return _globalConfiguration ??= GetConfigurationAtPath(GetGlobalConfigurationPath())
                                             ?? CreateDefaultConfiguration();
        }
    }

    public Task IgnoreJournalWarningAsync(ulong volumeSerial) =>
        QueueSave(GetGlobalConfigurationPath(), volumeSerial, CancellationToken.None);

    public bool IsJournalWarningIgnored(ulong volumeSerial)
    {
        lock (_saveLock)
        {
            return IgnoredJournalWarnings.Contains(volumeSerial);
        }
    }

    public static async Task<GitWizardConfiguration?> GetConfigurationAtPathAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var jsonText = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<GitWizardConfiguration>(jsonText);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, $"Failed to read configuration at {path}.");
        }

        return null;
    }

    public static GitWizardConfiguration? GetConfigurationAtPath(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var jsonText = File.ReadAllText(path);
            return JsonSerializer.Deserialize<GitWizardConfiguration>(jsonText);
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, $"Failed to read configuration at {path}.");
        }

        return null;
    }


    public static GitWizardConfiguration CreateDefaultConfiguration() =>
        CreateDefaultConfiguration(CurrentPlatform());

    internal static GitWizardConfiguration CreateDefaultConfiguration(OSPlatform platform)
    {
        var configuration = new GitWizardConfiguration();
        if (platform == OSPlatform.Windows)
        {
            configuration.SearchPaths.Add("%USERPROFILE%");
            configuration.IgnoredPaths.Add("%APPDATA%");
            configuration.IgnoredPaths.Add("%WINDIR%");
        }
        else
        {
            configuration.SearchPaths.Add("~");
            if (platform == OSPlatform.OSX)
            {
                configuration.IgnoredPaths.Add("~/Library");
                configuration.IgnoredPaths.Add("~/.Trash");
            }
        }

        return configuration;
    }

    static OSPlatform CurrentPlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            return OSPlatform.Windows;
        }

        if (OperatingSystem.IsMacOS())
        {
            return OSPlatform.OSX;
        }

        return OSPlatform.Linux;
    }

    public Task SaveAsync(string path, CancellationToken cancellationToken = default) =>
        QueueSave(path, null, cancellationToken);

    Task QueueSave(string path, ulong? ignoredVolumeSerial, CancellationToken cancellationToken)
    {
        lock (_saveLock)
        {
            var snapshot = new GitWizardConfiguration
            {
                SearchPaths = new SortedSet<string>(SearchPaths, SearchPaths.Comparer),
                IgnoredPaths = new SortedSet<string>(IgnoredPaths, IgnoredPaths.Comparer),
                ForkPath = ForkPath,
                SkipHiddenDirectories = SkipHiddenDirectories,
                IncludeTempDirectories = IncludeTempDirectories
            };
            var previous = _lastSave;
            _lastSave = Task.Run(
                () => WriteAfterAsync(previous, snapshot, path, ignoredVolumeSerial, cancellationToken),
                CancellationToken.None);
            return _lastSave;
        }
    }

    async Task WriteAfterAsync(Task previous, GitWizardConfiguration snapshot, string path, ulong? ignoredVolumeSerial,
        CancellationToken cancellationToken)
    {
        // A save runs after its predecessor even when the predecessor failed or was cancelled.
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await WriteSnapshotAsync(snapshot, path, ignoredVolumeSerial, cancellationToken).ConfigureAwait(false);
    }

    async Task WriteSnapshotAsync(GitWizardConfiguration snapshot, string path, ulong? ignoredVolumeSerial,
        CancellationToken cancellationToken)
    {
        lock (_saveLock)
        {
            snapshot.IgnoredJournalWarnings.UnionWith(IgnoredJournalWarnings);
        }

        if (ignoredVolumeSerial is { } serial)
        {
            snapshot.IgnoredJournalWarnings.Add(serial);
        }

        await GitWizardReport.WriteAtomicAsync(path, (stream, token) =>
            JsonSerializer.SerializeAsync(stream, snapshot, SerializerOptions, token), cancellationToken).ConfigureAwait(false);
        if (ignoredVolumeSerial is { } savedSerial)
        {
            lock (_saveLock)
            {
                IgnoredJournalWarnings.Add(savedSerial);
            }
        }
    }

    public static async Task<GitWizardConfiguration> GetGlobalConfigurationAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _globalConfiguration) is { } current)
        {
            return current;
        }

        var config = await LoadConfigurationAsync(cancellationToken).ConfigureAwait(false);
        lock (ConfigurationLock)
        {
            return _globalConfiguration ??= config ?? CreateDefaultConfiguration();
        }
    }

    static Task<GitWizardConfiguration?> LoadConfigurationAsync(CancellationToken cancellationToken)
    {
        var path = GetGlobalConfigurationPath();
        return GetConfigurationAtPathAsync(path, cancellationToken);
    }
}

using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GitWizard;

public class GitWizardConfiguration : IJsonOnDeserialized
{
    static GitWizardConfiguration? _globalConfiguration;
    static readonly Lock ConfigurationLock = new();
    SortedSet<ulong>? _legacyIgnoredJournalWarningsV2;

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

    public SortedSet<string> SearchPaths { get; set; } = [];
    public SortedSet<string> IgnoredPaths { get; init; } = [];

    [JsonPropertyName("ignoredJournalWarnings")]
    public SortedSet<ulong> IgnoredJournalWarnings { get; init; } = [];

    [JsonInclude]
    [JsonPropertyName("ignoredJournalWarningsV2")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    SortedSet<ulong>? LegacyIgnoredJournalWarningsV2
    {
        get => null;
        set => _legacyIgnoredJournalWarningsV2 = value;
    }

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (_legacyIgnoredJournalWarningsV2 is null)
        {
            return;
        }

        IgnoredJournalWarnings.UnionWith(_legacyIgnoredJournalWarningsV2);
        _legacyIgnoredJournalWarningsV2 = null;
    }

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
        return Path.Combine(GitWizardApi.GetLocalFilesPath(), "config.json");
    }

    public static GitWizardConfiguration GetGlobalConfiguration()
    {
        lock (ConfigurationLock)
        {
            _globalConfiguration ??= GetConfigurationAtPath(GetGlobalConfigurationPath())
                                     ?? CreateDefaultConfiguration();
        }

        return _globalConfiguration;
    }

    public static void SaveGlobalConfiguration(GitWizardConfiguration configuration)
    {
        configuration.Save(GetGlobalConfigurationPath());
    }

    public static Task SaveGlobalConfigurationAsync(GitWizardConfiguration configuration)
    {
        return configuration.SaveAsync(GetGlobalConfigurationPath());
    }

    public async Task IgnoreJournalWarningAsync(ulong volumeSerial)
    {
        var added = IgnoredJournalWarnings.Add(volumeSerial);
        try
        {
            var path = GetGlobalConfigurationPath();
            Directory.CreateDirectory(GitWizardApi.GetLocalFilesPath());
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(this, SerializerOptions)).ConfigureAwait(false);
        }
        catch
        {
            if (added)
            {
                IgnoredJournalWarnings.Remove(volumeSerial);
            }

            throw;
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


    public static GitWizardConfiguration CreateDefaultConfiguration()
    {
        var configuration = new GitWizardConfiguration();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            configuration.SearchPaths.Add("%USERPROFILE%");
            configuration.IgnoredPaths.Add("%APPDATA%");
            configuration.IgnoredPaths.Add("%WINDIR%");
        }
        else
        {
            configuration.SearchPaths.Add("~");
        }

        return configuration;
    }

    public void Save(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(this, SerializerOptions));
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, $"Error: Failed to save configuration to path: {path}.");
        }
    }

    public async Task SaveAsync(string path, CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        try
        {
            var jsonText = JsonSerializer.Serialize(this, SerializerOptions);
            await File.WriteAllTextAsync(path, jsonText, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            GitWizardLog.LogException(exception, $"Error: Failed to save configuration to path: {path}.");
        }
    }

    public static async Task<GitWizardConfiguration> GetGlobalConfigurationAsync(CancellationToken cancellationToken = default)
    {
        if (_globalConfiguration != null)
        {
            return _globalConfiguration;
        }

        lock (ConfigurationLock)
        {
            if (_globalConfiguration != null)
            {
                return _globalConfiguration;
            }
        }

        var config = await LoadConfigurationAsync(cancellationToken).ConfigureAwait(false);
        _globalConfiguration = config ?? CreateDefaultConfiguration();
        return _globalConfiguration;
    }

    static Task<GitWizardConfiguration?> LoadConfigurationAsync(CancellationToken cancellationToken)
    {
        var path = GetGlobalConfigurationPath();
        return GetConfigurationAtPathAsync(path, cancellationToken);
    }
}

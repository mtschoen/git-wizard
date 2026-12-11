using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace GitWizard;

public partial class GitWizardReport
{
    /// <summary>
    /// Upserts the refreshed repositories and probe entries into the existing report DOM, bounds the
    /// probe cache, stamps the schema version and returns the merged JSON text. Pure in-memory work
    /// used by <see cref="MergeIntoFileAsync"/>.
    /// </summary>
    static string ApplyRefreshedEntries(JsonObject root, GitWizardReport refreshed, ICollection<string> repositoryPaths)
    {
        if (root[nameof(Repositories)] is not JsonObject repositories)
        {
            repositories = new JsonObject();
            root[nameof(Repositories)] = repositories;
        }

        foreach (var (path, repository) in repositories)
        {
            if (!refreshed.Repositories.ContainsKey(path) && repository is JsonObject entry)
            {
                RedactStoredRemoteUrls(entry);
            }
        }

        // Replace only the refreshed repos; retain the other fields on existing entries.
        foreach (var kvp in refreshed.Repositories)
        {
            repositories[kvp.Key] = JsonSerializer.SerializeToNode(kvp.Value, SerializerOptions);
        }

        root[nameof(Repositories)] = OrderPropertiesOrdinally(repositories);

        if (root[nameof(NonRepositoryProbes)] is not JsonObject probes)
        {
            probes = new JsonObject();
            root[nameof(NonRepositoryProbes)] = probes;
        }

        foreach (var path in repositoryPaths)
        {
            var key = GitWizardApi.NormalizePath(path);
            if (refreshed.NonRepositoryProbes.TryGetValue(key, out var entry))
            {
                probes[key] = JsonSerializer.SerializeToNode(entry, SerializerOptions);
            }
            else
            {
                probes.Remove(key);
            }
        }

        EvictLeastRecentlyUsedProbes(probes, NonRepositoryProbeCache.DefaultCapacity);

        root[nameof(SchemaVersion)] = CurrentSchemaVersion;

        return root.ToJsonString(SerializerOptions);
    }

    static void RedactStoredRemoteUrls(JsonObject repository)
    {
        if (repository[nameof(GitWizardRepository.RemoteUrls)] is JsonArray urls)
        {
            foreach (var node in urls.ToArray())
            {
                if (node is JsonValue value && value.TryGetValue<string>(out var url))
                {
                    var displayUrl = RemoteUrlDisplay.WithoutUserInfo(url);
                    if (!string.Equals(url, displayUrl, StringComparison.Ordinal))
                    {
                        value.ReplaceWith(displayUrl);
                    }
                }
            }
        }

        RedactChildren(repository[nameof(GitWizardRepository.Submodules)]);
        RedactChildren(repository[nameof(GitWizardRepository.Worktrees)]);
    }

    static void RedactChildren(JsonNode? children)
    {
        if (children is JsonObject repositories)
        {
            foreach (var (_, repository) in repositories)
            {
                if (repository is JsonObject entry)
                {
                    RedactStoredRemoteUrls(entry);
                }
            }
        }
    }

    /// <summary>
    /// Builds the report returned from a merge: deserializes the merged JSON and overlays the
    /// freshly refreshed repositories so they carry their full in-memory state.
    /// </summary>
    static GitWizardReport BuildMergeResult(string jsonText, GitWizardReport refreshed, GitWizardConfiguration configuration)
    {
        // Build the returned view: deserialize the merged DOM (gives every entry; non-[JsonInclude]
        // private-set fields like CurrentBranch on UNTOUCHED entries still read back null, while
        // Submodules and Worktrees round-trip with StringComparer.Ordinal), then overlay the
        // freshly-refreshed repos so the RETURNED target entries carry their full in-memory state.
        // The ON-DISK file preserves untouched fields other than credentials.
        var result = JsonSerializer.Deserialize<GitWizardReport>(jsonText)
                     ?? new GitWizardReport(configuration);
        foreach (var kvp in refreshed.Repositories)
        {
            result.Repositories[kvp.Key] = kvp.Value;
        }

        return result;
    }

    // The merged probe collection holds persisted entries from earlier runs plus the new ones, so the
    // bound applies to the whole collection. Unrelated entries survive unless they are least recently used.
    static void EvictLeastRecentlyUsedProbes(JsonObject probes, int capacity)
    {
        if (probes.Count <= capacity)
        {
            return;
        }

        var evictionOrder = probes
            .Select(pair => (pair.Key, LastUsedUtc: pair.Value?.Deserialize<NonRepositoryProbeEntry>(SerializerOptions)?.LastUsedUtc
                                                    ?? DateTimeOffset.MinValue))
            .OrderBy(candidate => candidate.LastUsedUtc)
            .ThenBy(candidate => candidate.Key, StringComparer.Ordinal)
            .Take(probes.Count - capacity)
            .ToArray();
        foreach (var (key, _) in evictionOrder)
        {
            probes.Remove(key);
        }
    }

    /// <summary>Parses report JSON text; malformed JSON is logged and treated as an empty report.</summary>
    static JsonObject? ParseReportObject(string json, string path)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException exception)
        {
            GitWizardLog.LogException(exception,
                $"Failed to parse report at {path}; starting merge from an empty report.");
            return null;
        }
    }

    /// <summary>
    /// Builds the JSON tree that <see cref="SaveAsync"/> and <see cref="SaveAtomicAsync"/> write. Report-level state is assembled into a <see cref="JsonObject"/>
    /// from dictionary copies taken under <c>lock (Repositories)</c> and <c>lock (NonRepositoryProbes)</c>;
    /// each top-level repository is serialized on its own, one at a time, under that repository's refresh
    /// gate, so an in-flight <c>Refresh</c> on that repository (including submodule and worktree refreshes
    /// driven through it) can neither make the serializer throw nor leave a half-written repository in the
    /// tree. A <c>Refresh</c> called directly on a child <c>Submodules</c> or <c>Worktrees</c> instance
    /// takes only the child's gate and is not covered. No gate is held while the caller writes the tree to
    /// disk, and at most one gate is held at a time, so no lock order arises.
    /// </summary>
    internal JsonObject CreateSerializationNode()
    {
        KeyValuePair<string, GitWizardRepository>[] repositoryEntries;
        lock (Repositories)
        {
            repositoryEntries = [.. Repositories];
        }

        SortedDictionary<string, NonRepositoryProbeEntry> probesSnapshot;
        lock (NonRepositoryProbes)
        {
            probesSnapshot = new SortedDictionary<string, NonRepositoryProbeEntry>(
                NonRepositoryProbes, GitWizardApi.PathComparer);
        }

        var repositories = new JsonObject();
        foreach (var (path, repository) in repositoryEntries)
        {
            repositories[path] = repository.SerializeConsistently(SerializerOptions);
        }

        var root = new JsonObject();
        AddNonDefaultProperty(root, nameof(SchemaVersion), SchemaVersion);
        AddNonDefaultProperty(root, nameof(BranchScope), BranchScope);
        AddNonDefaultProperty(root, nameof(SearchPaths), SearchPaths);
        AddNonDefaultProperty(root, nameof(IgnoredPaths), IgnoredPaths);
        AddNonDefaultProperty(root, nameof(SkipHiddenDirectories), SkipHiddenDirectories);
        AddNonDefaultProperty(root, nameof(IncludeTempDirectories), IncludeTempDirectories);
        root[nameof(Repositories)] = repositories;
        AddNonDefaultProperty(root, nameof(DeletedPaths), DeletedPaths);
        AddNonDefaultProperty(root, nameof(NonRepositoryPaths), NonRepositoryPaths);
        root[nameof(NonRepositoryProbes)] = JsonSerializer.SerializeToNode(probesSnapshot, SerializerOptions);
        AddNonDefaultProperty(root, "run", Run);
        return root;
    }

    static void AddNonDefaultProperty<T>(JsonObject root, string name, T value)
    {
        if (!EqualityComparer<T>.Default.Equals(value, default))
        {
            root[name] = JsonSerializer.SerializeToNode(value, SerializerOptions);
        }
    }

    static JsonObject OrderPropertiesOrdinally(JsonObject source)
    {
        var entries = source.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
        source.Clear();
        var ordered = new JsonObject();
        foreach (var (key, value) in entries)
        {
            ordered[key] = value;
        }

        return ordered;
    }

    static void TryDeleteTempFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch (Exception cleanupException)
        {
            GitWizardLog.LogException(cleanupException, $"Failed to clean up temp file {tempPath}.");
        }
    }
}

internal sealed class OrdinalSortedDictionaryConverter<TValue> : JsonConverter<SortedDictionary<string, TValue?>>
    where TValue : class
{
    public override SortedDictionary<string, TValue?>? Read(ref Utf8JsonReader reader, Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException(
                $"Expected StartObject token when reading {typeToConvert.Name}, got {reader.TokenType}.");
        }

        var result = new SortedDictionary<string, TValue?>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return result;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException($"Expected PropertyName token, got {reader.TokenType}.");
            }

            var key = reader.GetString()
                      ?? throw new JsonException("Dictionary key cannot be null.");
            if (!reader.Read())
            {
                throw new JsonException("Unexpected end of JSON while reading dictionary value.");
            }

            result[key] = reader.TokenType == JsonTokenType.Null
                ? null
                : JsonSerializer.Deserialize<TValue>(ref reader, options);
        }

        throw new JsonException("Unexpected end of JSON while reading dictionary.");
    }

    public override void Write(Utf8JsonWriter writer, SortedDictionary<string, TValue?> value,
        JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var (key, entry) in value)
        {
            writer.WritePropertyName(key);
            if (entry is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                JsonSerializer.Serialize(writer, entry, options);
            }
        }

        writer.WriteEndObject();
    }
}

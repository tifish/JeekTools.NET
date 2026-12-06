using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace JeekTools;

/// <summary>JSON load/save helpers for settings files, including a three-way
/// merge that lets multiple app instances write concurrently without losing
/// each other's changes.</summary>
public static class JsonSettingsFile
{
    private const string ReflectionMessage = "Use the JsonTypeInfo<T> overload for trimming and Native AOT compatibility.";

    private static JsonSerializerOptions? _jsonOptions;

    public static JsonSerializerOptions JsonOptions
    {
        [RequiresUnreferencedCode(ReflectionMessage)]
        [RequiresDynamicCode(ReflectionMessage)]
        get => _jsonOptions ??= new()
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() },
        };
    }

    public static bool TryLoad<T>(string path, JsonTypeInfo<T> typeInfo, out T settings)
        where T : new()
    {
        settings = new T();

        try
        {
            if (!File.Exists(path))
                return false;

            settings = JsonSerializer.Deserialize(File.ReadAllText(path), typeInfo) ?? new T();
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string Serialize<T>(T settings, JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Serialize(settings, typeInfo);

    public static T Clone<T>(T value, JsonTypeInfo<T> typeInfo) where T : class, new() =>
        JsonSerializer.Deserialize(Serialize(value, typeInfo), typeInfo) ?? new T();

    public static bool TryMergeAndWrite<T>(
        string path,
        T baseline,
        T local,
        Action<T> normalize,
        bool forceAllLocal,
        JsonTypeInfo<T> typeInfo,
        out T merged)
        where T : class, new()
    {
        merged = local;
        try
        {
            using var lease = SharedDataFile.Acquire(path);
            var latest = TryLoad(path, typeInfo, out T disk) ? disk : Clone(baseline, typeInfo);
            normalize(latest);

            if (forceAllLocal)
            {
                merged = Clone(local, typeInfo);
            }
            else
            {
                var baselineNode = JsonSerializer.SerializeToNode(baseline, typeInfo) as JsonObject ?? new();
                var localNode = JsonSerializer.SerializeToNode(local, typeInfo) as JsonObject ?? new();
                var resultNode = JsonSerializer.SerializeToNode(latest, typeInfo) as JsonObject ?? new();
                foreach (var property in localNode)
                {
                    baselineNode.TryGetPropertyValue(property.Key, out var baselineValue);
                    if (!JsonNode.DeepEquals(property.Value, baselineValue))
                        resultNode[property.Key] = property.Value?.DeepClone();
                }
                merged = resultNode.Deserialize(typeInfo) ?? new T();
            }

            normalize(merged);
            SharedDataFile.WriteAllTextAtomic(path, Serialize(merged, typeInfo));
            return true;
        }
        catch
        {
            return false;
        }
    }

    [RequiresUnreferencedCode(ReflectionMessage)]
    [RequiresDynamicCode(ReflectionMessage)]
    public static bool TryLoad<T>(string path, out T settings)
        where T : new()
    {
        settings = new T();

        try
        {
            if (!File.Exists(path))
                return false;

            settings = JsonSerializer.Deserialize<T>(
                File.ReadAllText(path),
                JsonOptions) ?? new T();
            return true;
        }
        catch
        {
            return false;
        }
    }

    [RequiresUnreferencedCode(ReflectionMessage)]
    [RequiresDynamicCode(ReflectionMessage)]
    public static string Serialize<T>(T settings) =>
        JsonSerializer.Serialize(settings, JsonOptions);

    [RequiresUnreferencedCode(ReflectionMessage)]
    [RequiresDynamicCode(ReflectionMessage)]
    public static T Clone<T>(T value) where T : class, new() =>
        JsonSerializer.Deserialize<T>(Serialize(value), JsonOptions) ?? new T();

    /// <summary>
    /// Writes <paramref name="local"/> to <paramref name="path"/> under a
    /// cross-process lock, keeping changes another process saved since
    /// <paramref name="baseline"/> was read: only properties that differ between
    /// baseline and local overwrite the on-disk values. With
    /// <paramref name="forceAllLocal"/> the disk state is ignored and all local
    /// values win (used when writing to a brand-new file location).
    /// </summary>
    [RequiresUnreferencedCode(ReflectionMessage)]
    [RequiresDynamicCode(ReflectionMessage)]
    public static bool TryMergeAndWrite<T>(
        string path,
        T baseline,
        T local,
        Action<T> normalize,
        bool forceAllLocal,
        out T merged)
        where T : class, new()
    {
        merged = local;
        try
        {
            using var lease = SharedDataFile.Acquire(path);
            var latest = TryLoad(path, out T disk) ? disk : Clone(baseline);
            normalize(latest);

            if (forceAllLocal)
            {
                merged = Clone(local);
            }
            else
            {
                var baselineNode = JsonSerializer.SerializeToNode(baseline, JsonOptions) as JsonObject ?? new();
                var localNode = JsonSerializer.SerializeToNode(local, JsonOptions) as JsonObject ?? new();
                var resultNode = JsonSerializer.SerializeToNode(latest, JsonOptions) as JsonObject ?? new();
                foreach (var property in localNode)
                {
                    baselineNode.TryGetPropertyValue(property.Key, out var baselineValue);
                    if (!JsonNode.DeepEquals(property.Value, baselineValue))
                        resultNode[property.Key] = property.Value?.DeepClone();
                }
                merged = resultNode.Deserialize<T>(JsonOptions) ?? new T();
            }

            normalize(merged);
            SharedDataFile.WriteAllTextAtomic(path, Serialize(merged));
            return true;
        }
        catch
        {
            return false;
        }
    }
}

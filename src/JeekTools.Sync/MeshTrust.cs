using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace JeekTools.Sync;

/// <summary>
/// Strongly-typed node entry in a decentralized mesh peer directory.
/// Used by apps with typed DTOs / OpenAPI contracts (e.g. JeekPhoto).
/// </summary>
public sealed record MeshNodeEntry(
    string DeviceId,
    string Name,
    string Platform,
    string Role,
    string Pin,
    IReadOnlyList<string> LanHosts,
    string PublicHost,
    long UpdatedAt,
    string IntroducedBy = "");

/// <summary>Result of merging a typed remote mesh directory and revocation set into local state.</summary>
public sealed record MeshTypedMergeResult(
    IReadOnlyDictionary<string, MeshNodeEntry> Directory,
    IReadOnlyDictionary<string, long> Revoked,
    IReadOnlyList<MeshNodeEntry> DiscoveredConnectablePeers,
    IReadOnlyList<string> NewlyRevokedDeviceIds);

/// <summary>
/// Pure cryptographic and merge helpers for decentralized mesh authorization and peer directory gossip.
/// Shared wire semantics with JeekTools.Android (:jeektools-sync) MeshTrust.kt.
/// </summary>
public static class MeshTrust
{
    public const int MaxDirectoryEntries = 64;
    public const int MaxRevokedEntries = 128;
    public const int MaxAcceptedKeys = 4;
    public const int MaxLanEndpoints = 8;

    public static bool IsValidHex64(string? value)
        => value is { Length: 64 } && value.All(IsAsciiHex);

    public static bool IsValidHex32(string? value)
        => value is { Length: 32 } && value.All(IsAsciiHex);

    public static string NormalizeHex64(string? value)
        => IsValidHex64(value) ? value!.ToLowerInvariant() : "";

    public static string NormalizeHex32(string? value)
        => IsValidHex32(value) ? value!.ToLowerInvariant() : "";

    public static bool IsValidDeviceId(string? value)
        => value is { Length: >= 1 and <= 64 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static bool IsValidService(string? value)
        => value is { Length: >= 1 and <= 32 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static string GenerateKeyHex() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public static string GenerateIdHex() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    public static string ComputeAuthProof(
        string meshKeyHex,
        string nonce,
        string clientDeviceId,
        string serverPin,
        string service = "jeek")
    {
        if (!IsValidHex64(meshKeyHex)) throw new ArgumentException("Invalid mesh key", nameof(meshKeyHex));
        if (!IsValidHex64(nonce)) throw new ArgumentException("Invalid mesh challenge nonce", nameof(nonce));
        if (!IsValidDeviceId(clientDeviceId)) throw new ArgumentException("Invalid client device id", nameof(clientDeviceId));
        if (!IsValidHex64(serverPin)) throw new ArgumentException("Invalid server fingerprint", nameof(serverPin));
        if (!IsValidService(service)) throw new ArgumentException("Invalid service domain", nameof(service));

        var key = Convert.FromHexString(meshKeyHex);
        var payload = $"{service.ToLowerInvariant()}-mesh-auth-v1:{nonce.ToLowerInvariant()}:{clientDeviceId}:{serverPin.ToLowerInvariant()}";
        var message = Encoding.UTF8.GetBytes(payload);
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, message));
    }

    public static bool VerifyAuthProof(
        IEnumerable<string> meshKeysHex,
        string nonce,
        string clientDeviceId,
        string serverPin,
        string proof,
        string service = "jeek")
    {
        if (!IsValidHex64(proof) || !IsValidHex64(nonce) || !IsValidDeviceId(clientDeviceId)
            || !IsValidHex64(serverPin) || !IsValidService(service))
        {
            return false;
        }

        var provided = Convert.FromHexString(proof);
        var payload = $"{service.ToLowerInvariant()}-mesh-auth-v1:{nonce.ToLowerInvariant()}:{clientDeviceId}:{serverPin.ToLowerInvariant()}";
        var message = Encoding.UTF8.GetBytes(payload);
        foreach (var hex in meshKeysHex)
        {
            if (!IsValidHex64(hex)) continue;
            var expected = HMACSHA256.HashData(Convert.FromHexString(hex), message);
            if (CryptographicOperations.FixedTimeEquals(expected, provided))
                return true;
        }
        return false;
    }

    private const long MaxFutureSkewMs = 10L * 60 * 1000; // 10 minutes future clock skew ceiling

    private static long ClampTimestampMs(long ts, long maxAllowedMs)
    {
        if (ts <= 0)
            return 0L;
        return Math.Min(ts, maxAllowedMs);
    }

    private static bool IsSafeHost(string host)
    {
        if (host.Length is < 1 or > 253)
            return false;
        foreach (var ch in host)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch) || ch is '/' or '\\' or '@' or '?' or '#')
                return false;
        }
        return true;
    }

    public static bool IsValidHostPort(string? hostPort)
    {
        if (string.IsNullOrWhiteSpace(hostPort)) return false;
        var text = hostPort.Trim();
        if (text.Length is < 3 or > 260)
            return false;

        string host;
        string portText;
        if (text.StartsWith('['))
        {
            var close = text.IndexOf(']');
            if (close <= 1 || close >= text.Length - 2 || text[close + 1] != ':')
                return false;
            host = text[1..close];
            portText = text[(close + 2)..];
        }
        else
        {
            var colon = text.LastIndexOf(':');
            if (colon <= 0 || text.IndexOf(':') != colon)
                return false;
            host = text[..colon];
            portText = text[(colon + 1)..];
        }

        return IsSafeHost(host)
            && int.TryParse(portText, out var port)
            && port is >= 1 and <= 65535;
    }

    public static bool IsConnectable(MeshNodeEntry entry)
        => IsValidHex64(entry.Pin)
            && (entry.LanHosts.Any(IsValidHostPort) || IsValidHostPort(entry.PublicHost));

    public static MeshNodeEntry SanitizeTypedEntry(MeshNodeEntry raw)
    {
        var id = raw.DeviceId.Trim();
        var name = (raw.Name ?? "").Trim();
        if (name.Length > 100) name = name[..100];
        if (name.Length == 0) name = id[..Math.Min(8, id.Length)];

        var platform = raw.Platform is "windows" or "android" or "linux" or "macos" ? raw.Platform : "windows";
        var role = raw.Role is "server" or "phone" or "viewer" or "peer" ? raw.Role : "peer";
        var pin = NormalizeHex64(raw.Pin);
        var lan = (raw.LanHosts ?? [])
            .Select(h => h?.Trim() ?? "")
            .Where(IsValidHostPort)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxLanEndpoints)
            .ToList();
        var pub = IsValidHostPort(raw.PublicHost) ? raw.PublicHost.Trim() : "";
        var introducer = (raw.IntroducedBy ?? "").Trim();
        if (introducer.Length > 100) introducer = introducer[..100];

        return new MeshNodeEntry(
            DeviceId: id,
            Name: name,
            Platform: platform,
            Role: role,
            Pin: pin,
            LanHosts: lan,
            PublicHost: pub,
            UpdatedAt: Math.Max(0L, raw.UpdatedAt),
            IntroducedBy: introducer);
    }

    public static MeshTypedMergeResult MergeTypedDirectory(
        IReadOnlyDictionary<string, MeshNodeEntry> localDirectory,
        IReadOnlyDictionary<string, long> localRevoked,
        IEnumerable<MeshNodeEntry>? remoteDirectory,
        IReadOnlyDictionary<string, long>? remoteRevoked,
        string localDeviceId,
        string introducerName)
    {
        var mergedRevoked = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (k, v) in localRevoked)
        {
            if (IsValidDeviceId(k) && v > 0)
                mergedRevoked[k] = v;
        }

        var maxAllowedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + MaxFutureSkewMs;
        var newlyRevoked = new List<string>();
        if (remoteRevoked is not null)
        {
            foreach (var (k, rawTs) in remoteRevoked)
            {
                if (!IsValidDeviceId(k) || k == localDeviceId || rawTs <= 0) continue;
                var ts = ClampTimestampMs(rawTs, maxAllowedMs);
                var old = mergedRevoked.GetValueOrDefault(k, 0L);
                if (ts > old)
                {
                    mergedRevoked[k] = ts;
                    if (old == 0L) newlyRevoked.Add(k);
                }
            }
        }

        if (mergedRevoked.Count > MaxRevokedEntries)
        {
            mergedRevoked = mergedRevoked
                .OrderByDescending(p => p.Value)
                .Take(MaxRevokedEntries)
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        }

        var mergedDir = new Dictionary<string, MeshNodeEntry>(StringComparer.Ordinal);
        foreach (var (k, v) in localDirectory)
        {
            if (!IsValidDeviceId(k)) continue;
            mergedDir[k] = SanitizeTypedEntry(v with { DeviceId = k });
        }

        var discovered = new List<MeshNodeEntry>();
        if (remoteDirectory is not null)
        {
            foreach (var raw in remoteDirectory)
            {
                var id = raw.DeviceId?.Trim() ?? "";
                if (!IsValidDeviceId(id) || id == localDeviceId) continue;
                var incoming = SanitizeTypedEntry(raw with { DeviceId = id, UpdatedAt = ClampTimestampMs(raw.UpdatedAt, maxAllowedMs) });
                var revokedAt = mergedRevoked.GetValueOrDefault(id, 0L);
                if (revokedAt > 0 && incoming.UpdatedAt <= revokedAt) continue;

                if (!mergedDir.TryGetValue(id, out var existing))
                {
                    if (mergedDir.Count >= MaxDirectoryEntries) continue;
                    if (incoming.IntroducedBy.Length == 0 && introducerName.Length > 0)
                        incoming = incoming with { IntroducedBy = introducerName };
                    mergedDir[id] = incoming;
                    if (IsConnectable(incoming)) discovered.Add(incoming);
                }
                else if (incoming.UpdatedAt > existing.UpdatedAt
                    || (existing.Pin.Length == 0 && incoming.Pin.Length > 0))
                {
                    var keepIntroducer = incoming.IntroducedBy.Length > 0
                        ? incoming.IntroducedBy
                        : (existing.IntroducedBy.Length > 0 ? existing.IntroducedBy : introducerName);
                    incoming = incoming with { IntroducedBy = keepIntroducer };
                    mergedDir[id] = incoming;
                    if (IsConnectable(incoming)) discovered.Add(incoming);
                }
            }
        }

        foreach (var key in mergedDir.Keys.ToArray())
        {
            if (key == localDeviceId) continue;
            var revokedAt = mergedRevoked.GetValueOrDefault(key, 0L);
            if (revokedAt > 0 && mergedDir[key].UpdatedAt <= revokedAt)
            {
                mergedDir.Remove(key);
                if (!newlyRevoked.Contains(key)) newlyRevoked.Add(key);
            }
        }

        return new MeshTypedMergeResult(mergedDir, mergedRevoked, discovered, newlyRevoked);
    }

    // ---- JsonObject helpers (used by JeekMusic and dynamic JSON mesh protocols) ----

    public sealed record MergeResult(
        JsonObject Directory,
        JsonObject Revoked,
        IReadOnlyList<JsonObject> DiscoveredConnectablePeers,
        IReadOnlyList<string> NewlyRevokedDeviceIds);

    public static MergeResult MergeDirectory(
        JsonObject localDirectory,
        JsonObject localRevoked,
        JsonObject? remoteDirectory,
        JsonObject? remoteRevoked,
        string localDeviceId,
        string introducerName)
    {
        var mergedRevoked = new JsonObject();
        foreach (var pair in localRevoked)
            if (IsValidDeviceId(pair.Key)) mergedRevoked[pair.Key] = ReadLong(pair.Value);

        var maxAllowedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + MaxFutureSkewMs;
        var newlyRevoked = new List<string>();
        if (remoteRevoked is not null)
        {
            foreach (var pair in remoteRevoked)
            {
                if (!IsValidDeviceId(pair.Key) || pair.Key == localDeviceId) continue;
                var rawTs = ReadLong(pair.Value);
                if (rawTs <= 0) continue;
                var ts = ClampTimestampMs(rawTs, maxAllowedMs);
                var old = mergedRevoked[pair.Key] is { } existing ? ReadLong(existing) : 0L;
                if (ts > old)
                {
                    mergedRevoked[pair.Key] = ts;
                    if (old == 0L) newlyRevoked.Add(pair.Key);
                }
            }
        }

        if (mergedRevoked.Count > MaxRevokedEntries)
        {
            var keep = mergedRevoked.OrderByDescending(p => ReadLong(p.Value)).Take(MaxRevokedEntries).ToArray();
            mergedRevoked = new JsonObject();
            foreach (var p in keep) mergedRevoked[p.Key] = p.Value?.DeepClone();
        }

        var mergedDir = new JsonObject();
        foreach (var pair in localDirectory)
        {
            if (!IsValidDeviceId(pair.Key) || pair.Value is not JsonObject obj) continue;
            mergedDir[pair.Key] = SanitizeEntry(pair.Key, obj);
        }

        var discovered = new List<JsonObject>();
        if (remoteDirectory is not null)
        {
            foreach (var pair in remoteDirectory)
            {
                var id = pair.Key;
                if (!IsValidDeviceId(id) || id == localDeviceId || pair.Value is not JsonObject raw) continue;
                var incoming = SanitizeEntry(id, raw);
                var incomingUpdated = ClampTimestampMs(ReadLong(incoming["updatedAt"]), maxAllowedMs);
                incoming["updatedAt"] = incomingUpdated;
                var revokedAt = mergedRevoked[id] is { } r ? ReadLong(r) : 0L;
                if (revokedAt > 0 && incomingUpdated <= revokedAt) continue;

                var existing = mergedDir[id] as JsonObject;
                if (existing is null)
                {
                    if (mergedDir.Count >= MaxDirectoryEntries) continue;
                    if (ReadString(incoming["introducedBy"]).Length == 0 && introducerName.Length > 0)
                        incoming["introducedBy"] = introducerName;
                    mergedDir[id] = incoming;
                    if (IsConnectable(incoming)) discovered.Add(incoming.DeepClone().AsObject());
                }
                else
                {
                    var oldUpdated = ReadLong(existing["updatedAt"]);
                    var oldPin = ReadString(existing["pin"]);
                    var newPin = ReadString(incoming["pin"]);
                    if (incomingUpdated > oldUpdated || (oldPin.Length == 0 && newPin.Length > 0))
                    {
                        if (ReadString(incoming["introducedBy"]).Length == 0)
                        {
                            var keepIntroducer = ReadString(existing["introducedBy"]);
                            if (keepIntroducer.Length == 0) keepIntroducer = introducerName;
                            if (keepIntroducer.Length > 0) incoming["introducedBy"] = keepIntroducer;
                        }
                        mergedDir[id] = incoming;
                        if (IsConnectable(incoming)) discovered.Add(incoming.DeepClone().AsObject());
                    }
                }
            }
        }

        foreach (var key in mergedDir.Select(p => p.Key).ToArray())
        {
            if (key == localDeviceId) continue;
            var revokedAt = mergedRevoked[key] is { } r ? ReadLong(r) : 0L;
            if (revokedAt > 0 && ReadLong(mergedDir[key]?["updatedAt"]) <= revokedAt)
            {
                mergedDir.Remove(key);
                if (!newlyRevoked.Contains(key)) newlyRevoked.Add(key);
            }
        }

        return new MergeResult(mergedDir, mergedRevoked, discovered, newlyRevoked);
    }

    public static bool IsConnectable(JsonObject entry)
    {
        if (!IsValidHex64(ReadString(entry["pin"]))) return false;
        var lan = entry["lanEndpoints"] as JsonArray;
        var hasLan = lan is not null && lan.OfType<JsonObject>().Any(IsValidEndpoint);
        var hasExt = entry["externalEndpoint"] is JsonObject ext && IsValidEndpoint(ext);
        return hasLan || hasExt;
    }

    public static bool IsValidEndpoint(JsonObject? ep)
    {
        if (ep is null) return false;
        var host = ReadString(ep["host"]).Trim();
        var port = ReadLong(ep["port"]);
        return IsSafeHost(host) && port is >= 1 and <= 65535;
    }

    public static JsonObject SanitizeEntry(string deviceId, JsonObject raw)
    {
        var name = ReadString(raw["name"]).Trim();
        if (name.Length > 100) name = name[..100];
        if (name.Length == 0) name = deviceId[..Math.Min(8, deviceId.Length)];
        var platform = ReadString(raw["platform"]) is "windows" or "android" or "linux" or "macos"
            ? ReadString(raw["platform"])
            : "windows";
        var pin = NormalizeHex64(ReadString(raw["pin"]));
        var lan = new JsonArray();
        if (raw["lanEndpoints"] is JsonArray arr)
        {
            foreach (var item in arr.OfType<JsonObject>().Where(IsValidEndpoint).Take(MaxLanEndpoints))
                lan.Add((JsonNode)new JsonObject { ["host"] = ReadString(item["host"]).Trim(), ["port"] = (int)ReadLong(item["port"]) });
        }
        JsonObject? ext = raw["externalEndpoint"] is JsonObject e && IsValidEndpoint(e)
            ? new JsonObject { ["host"] = ReadString(e["host"]).Trim(), ["port"] = (int)ReadLong(e["port"]) }
            : null;
        var result = new JsonObject
        {
            ["deviceId"] = deviceId,
            ["name"] = name,
            ["platform"] = platform,
            ["pin"] = pin,
            ["lanEndpoints"] = lan,
            ["updatedAt"] = Math.Max(0L, ReadLong(raw["updatedAt"])),
        };
        if (ext is not null) result["externalEndpoint"] = ext;
        var introducer = ReadString(raw["introducedBy"]).Trim();
        if (introducer.Length > 0) result["introducedBy"] = introducer.Length > 100 ? introducer[..100] : introducer;
        var role = ReadString(raw["role"]).Trim();
        if (role is "server" or "phone" or "viewer" or "peer") result["role"] = role;
        return result;
    }

    private static bool IsAsciiHex(char c)
        => c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');

    private static string ReadString(JsonNode? node)
    {
        if (node is not JsonValue v) return "";
        if (v.TryGetValue<string>(out var s)) return s;
        return "";
    }

    private static long ReadLong(JsonNode? node)
    {
        if (node is not JsonValue v) return 0L;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (long)d;
        if (v.TryGetValue<JsonElement>(out var el))
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var parsed)) return parsed;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var parsedDouble) && double.IsFinite(parsedDouble)) return (long)parsedDouble;
        }
        return 0L;
    }
}

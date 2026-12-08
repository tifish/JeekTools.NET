namespace JeekTools.Sync;

/// <summary>
/// Replay-resistant, bounded, expiring single-use challenge nonce store for mesh authentication.
/// </summary>
public sealed class MeshChallengeStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (string DeviceId, DateTimeOffset ExpiresAt)> _pending = new(StringComparer.Ordinal);
    private readonly TimeSpan _ttl;
    private readonly int _maxPending;

    public MeshChallengeStore(TimeSpan? ttl = null, int maxPending = 128)
    {
        _ttl = ttl ?? TimeSpan.FromMinutes(2);
        _maxPending = Math.Max(8, maxPending);
    }

    /// <summary>Issues a fresh 256-bit hex challenge nonce bound to <paramref name="deviceId"/>.</summary>
    public string Issue(string deviceId, DateTimeOffset? now = null)
    {
        if (!MeshTrust.IsValidDeviceId(deviceId))
            throw new ArgumentException("Invalid device id", nameof(deviceId));

        var timestamp = now ?? DateTimeOffset.UtcNow;
        var nonce = MeshTrust.GenerateKeyHex();
        lock (_gate)
        {
            PruneLocked(timestamp);
            if (_pending.Count >= _maxPending)
            {
                var oldest = _pending.OrderBy(p => p.Value.ExpiresAt).First().Key;
                _pending.Remove(oldest);
            }
            _pending[nonce] = (deviceId, timestamp + _ttl);
        }
        return nonce;
    }

    /// <summary>Consumes a challenge nonce if it exists, matches <paramref name="deviceId"/>, and has not expired.</summary>
    public bool TryConsume(string deviceId, string nonce, DateTimeOffset? now = null)
    {
        if (!MeshTrust.IsValidDeviceId(deviceId) || !MeshTrust.IsValidHex64(nonce))
            return false;

        var normalizedNonce = nonce.ToLowerInvariant();
        var timestamp = now ?? DateTimeOffset.UtcNow;
        lock (_gate)
        {
            PruneLocked(timestamp);
            if (!_pending.Remove(normalizedNonce, out var entry))
                return false;
            return string.Equals(entry.DeviceId, deviceId, StringComparison.Ordinal) && entry.ExpiresAt > timestamp;
        }
    }

    private void PruneLocked(DateTimeOffset now)
    {
        if (_pending.Count == 0) return;
        foreach (var key in _pending.Where(p => p.Value.ExpiresAt <= now).Select(p => p.Key).ToArray())
            _pending.Remove(key);
    }
}

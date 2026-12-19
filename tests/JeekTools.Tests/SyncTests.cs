using System.Text;
using System.Text.Json.Nodes;
using JeekTools.Sync;
using Xunit;

namespace JeekTools.Tests;

public sealed class SyncTests
{
    [Fact]
    public void MeshTrust_RejectsUriInjectionInHostPortAndEndpoint()
    {
        Assert.True(MeshTrust.IsValidHostPort("192.168.1.5:8080"));
        Assert.True(MeshTrust.IsValidHostPort("[::1]:8080"));
        Assert.False(MeshTrust.IsValidHostPort("evil.com@good.com:8080"));
        Assert.False(MeshTrust.IsValidHostPort("host?foo=bar:8080"));
        Assert.False(MeshTrust.IsValidHostPort("host#frag:8080"));
        Assert.False(MeshTrust.IsValidEndpoint(new JsonObject { ["host"] = "a@b", ["port"] = 8080 }));
    }

    [Fact]
    public void MeshTrust_ClampsFutureRevocationTimestampsToPreventEvictionAttack()
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var legitId = MeshTrust.GenerateIdHex();
        var localRevoked = new Dictionary<string, long> { [legitId] = nowMs + 1000 };

        // Attackers push > MaxRevokedEntries fake revocations with long.MaxValue.
        var remoteRevoked = new Dictionary<string, long>();
        for (var i = 0; i < MeshTrust.MaxRevokedEntries + 20; i++)
            remoteRevoked[MeshTrust.GenerateIdHex()] = long.MaxValue;

        var result = MeshTrust.MergeTypedDirectory(
            new Dictionary<string, MeshNodeEntry>(),
            localRevoked,
            [],
            remoteRevoked,
            MeshTrust.GenerateIdHex(),
            "peer");

        // All remote timestamps must be clamped <= now + 10min (never long.MaxValue).
        Assert.All(result.Revoked.Values, ts => Assert.True(ts < long.MaxValue / 2));
    }

    [Fact]
    public async Task SyncUploadStore_RetransmittedEarlierChunkDoesNotTruncateFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "JeekSyncUpload_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var store = new SyncUploadStore(new SyncDirectoryOptions());
            var data = Encoding.UTF8.GetBytes("0123456789");

            var first = await store.AppendChunkAsync(
                dir, "dev1", "test.bin", 0, data.Length, null,
                new MemoryStream(data[..6]),
                (_, _, _) => throw new InvalidOperationException("Should not commit yet"),
                CancellationToken.None);
            Assert.Equal(6, first.ReceivedBytes);

            // Retransmit bytes 2..4 (offset > 0); file must stay 6 bytes long, not truncated to 4.
            var retry = await store.AppendChunkAsync(
                dir, "dev1", "test.bin", 2, data.Length, null,
                new MemoryStream(data[2..4]),
                (_, _, _) => throw new InvalidOperationException("Should not commit yet"),
                CancellationToken.None);
            Assert.Equal(6, retry.ReceivedBytes);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SyncDirectoryPool_ConcurrentGetOrWatchReturnsSingleInstance()
    {
        var dir = Path.Combine(Path.GetTempPath(), "JeekSyncPool_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var pool = new SyncDirectoryPool(new SyncDirectoryOptions());
            var instances = new SyncDirectoryWatcher[8];
            Parallel.For(0, instances.Length, i => instances[i] = pool.GetOrWatch(dir));
            Assert.All(instances, inst => Assert.Same(instances[0], inst));
            Assert.Equal(1, pool.WatchedCount);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

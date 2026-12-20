using System.Net;
using System.Net.Sockets;
using JeekTools.Sync;
using Xunit;

namespace JeekTools.Tests;

public sealed class LanDiscoveryAndPairingTests
{
    private static int GetFreeUdpPort()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
    }

    [Fact]
    public void LanNetworkGuard_ClassifiesLocalAndPublicAddresses()
    {
        Assert.True(LanNetworkGuard.IsLocalAddress(IPAddress.Loopback));
        Assert.True(LanNetworkGuard.IsLocalAddress(IPAddress.IPv6Loopback));
        Assert.True(LanNetworkGuard.IsLocalAddress(IPAddress.Parse("192.168.1.50")));
        Assert.True(LanNetworkGuard.IsLocalAddress(IPAddress.Parse("10.0.0.1")));
        Assert.True(LanNetworkGuard.IsLocalAddress(IPAddress.Parse("172.16.5.4")));
        Assert.True(LanNetworkGuard.IsLocalAddress(IPAddress.Parse("169.254.1.2")));
        Assert.True(LanNetworkGuard.IsLocalAddress(IPAddress.Parse("::ffff:192.168.1.2")));
        Assert.False(LanNetworkGuard.IsLocalAddress(IPAddress.Parse("100.64.0.1")));
        Assert.False(LanNetworkGuard.IsLocalAddress(IPAddress.Parse("8.8.8.8")));
        Assert.False(LanNetworkGuard.IsLocalAddress(null));
    }

    [Fact]
    public async Task LanDiscoveryBeacon_RespondsToProbeAndUnpairedDiscover()
    {
        var port = GetFreeUdpPort();
        var fp = MeshTrust.GenerateKeyHex();
        using var beacon = new LanDiscoveryBeacon(
            service: "jeektest",
            certificateFingerprint: fp,
            getAdvertisement: () => ("srv-123", "Test PC", 12345, ["192.168.1.10:12345"]),
            discoveryPort: port);
        beacon.Start();

        var probeReply = await LanDiscoveryBeacon.ProbeAsync(
            "jeektest",
            fp[..12],
            TimeSpan.FromSeconds(2),
            discoveryPort: port,
            targetAddress: IPAddress.Loopback);
        Assert.NotNull(probeReply);
        Assert.Equal("Test PC", probeReply!.Name);
        Assert.Equal(12345, probeReply.Port);
        Assert.Equal(fp, probeReply.Fingerprint);

        var wrongProbe = await LanDiscoveryBeacon.ProbeAsync(
            "jeektest",
            "000000000000",
            TimeSpan.FromMilliseconds(250),
            discoveryPort: port,
            targetAddress: IPAddress.Loopback);
        Assert.Null(wrongProbe);

        var discovered = await LanDiscoveryBeacon.DiscoverAsync(
            "jeektest",
            TimeSpan.FromSeconds(2),
            discoveryPort: port,
            targetAddress: IPAddress.Loopback);
        var server = Assert.Single(discovered);
        Assert.Equal("srv-123", server.ServerId);
        Assert.Equal("Test PC", server.Name);
        Assert.Equal(12345, server.Port);
        Assert.Equal(fp.ToUpperInvariant(), server.Fingerprint);
    }

    [Fact]
    public async Task LanPairingManager_SingleShotWrongCode_ApproveAndSingleClaim()
    {
        var now = DateTimeOffset.UtcNow;
        var mgr = new LanPairingManager<string, string>(
            snapshot => new LanPairAuthorization<string, string>(
                Device: "dev-1",
                DeviceId: "dev-1",
                DeviceName: snapshot.DeviceName,
                Payload: "token-xyz"),
            lifetime: TimeSpan.FromSeconds(60),
            utcNow: () => now);

        var start1 = mgr.StartSession("Pixel 9", null, "android", "phone", "192.168.1.20");
        Assert.NotNull(start1.Session);
        Assert.NotNull(start1.PollSecret);
        Assert.Equal(2, start1.Session!.Code.Length);
        Assert.Equal(3, start1.Session.Choices.Count);
        Assert.Contains(start1.Session.Code, start1.Session.Choices);

        // Concurrent request from different IP gets 409
        var conflict = mgr.StartSession("Other", null, "android", "phone", "192.168.1.99");
        Assert.Null(conflict.Session);
        Assert.Equal(409, conflict.ErrorStatusCode);

        // Wrong choice rejects immediately (single-shot)
        var decoy = start1.Session.Choices.First(c => c != start1.Session.Code);
        var wrong = mgr.SelectChoice(start1.Session.SessionId, decoy);
        Assert.False(wrong.Approved);
        Assert.Equal(LanPairingManager<string, string>.StatusRejected, wrong.Status);
        Assert.Equal(LanPairingManager<string, string>.ReasonWrongCode, wrong.Reason);

        var pollRejected = await mgr.WaitStatusAsync(start1.Session.SessionId, start1.PollSecret!, TimeSpan.FromMilliseconds(50), CancellationToken.None);
        Assert.NotNull(pollRejected);
        Assert.Equal(LanPairingManager<string, string>.StatusRejected, pollRejected!.Status);

        // New session: approve with right code -> single claim
        var start2 = mgr.StartSession("Pixel 9", null, "android", "phone", "192.168.1.20");
        var approved = mgr.SelectChoice(start2.Session!.SessionId, start2.Session.Code);
        Assert.True(approved.Approved);
        Assert.Equal("dev-1", approved.Device);

        var claimed = await mgr.WaitStatusAsync(start2.Session.SessionId, start2.PollSecret!, TimeSpan.FromMilliseconds(50), CancellationToken.None);
        Assert.NotNull(claimed);
        Assert.Equal(LanPairingManager<string, string>.StatusApproved, claimed!.Status);
        Assert.Equal("token-xyz", claimed.Payload);

        // Second claim returns null
        var secondClaim = await mgr.WaitStatusAsync(start2.Session.SessionId, start2.PollSecret!, TimeSpan.FromMilliseconds(50), CancellationToken.None);
        Assert.Null(secondClaim);
    }
}

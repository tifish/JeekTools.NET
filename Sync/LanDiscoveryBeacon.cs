using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekTools.Sync;

/// <summary>LAN discovery response payload returned by <see cref="LanDiscoveryBeacon"/>.</summary>
public sealed record LanDiscoveryReply(
    string Service,
    string Name,
    string Fingerprint,
    int Port,
    IReadOnlyList<string> Hosts,
    string Nonce);

/// <summary>
/// Zero-idle-traffic UDP LAN auto-discovery responder (and client probe) shared by Jeek apps
/// (JeekPhoto, JeekMusic, etc.).
/// Sits completely silent until a paired client sends a small UDP probe containing the service
/// name and its server certificate fingerprint prefix (<c>fpPrefix</c>); only matching servers
/// reply via UDP unicast with their current LAN addresses and port, so DHCP IP changes recover
/// automatically without background broadcast spam or exposing unpaired servers.
/// </summary>
public sealed class LanDiscoveryBeacon : IDisposable
{
    public const int DefaultPort = 47821;
    public const string DefaultMulticastAddress = "239.255.74.75";

    private static readonly ILogger Log = LogManager.CreateLogger(nameof(LanDiscoveryBeacon));
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private sealed class ProbePacket
    {
        public string Type { get; set; } = "";
        public string Service { get; set; } = "";
        public string FpPrefix { get; set; } = "";
        public string Nonce { get; set; } = "";
    }

    private sealed class ReplyPacket
    {
        public string Type { get; set; } = "reply";
        public string Service { get; set; } = "";
        public string Name { get; set; } = "";
        public string Fp { get; set; } = "";
        public int Port { get; set; }
        public List<string> Hosts { get; set; } = [];
        public string Nonce { get; set; } = "";
    }

    private readonly string _service;
    private readonly string _fingerprint;
    private readonly Func<(string Name, int Port, IReadOnlyList<string> LanHosts)> _getAdvertisement;
    private readonly int _discoveryPort;
    private readonly CancellationTokenSource _cts = new();
    private UdpClient? _udp;
    private Task? _listenTask;

    public LanDiscoveryBeacon(
        string service,
        string certificateFingerprint,
        Func<(string Name, int Port, IReadOnlyList<string> LanHosts)> getAdvertisement,
        int discoveryPort = DefaultPort)
    {
        _service = service;
        _fingerprint = certificateFingerprint.Trim().ToLowerInvariant();
        _getAdvertisement = getAdvertisement;
        _discoveryPort = discoveryPort;
    }

    public int DiscoveryPort => _discoveryPort;

    public bool IsListening => _udp is not null;

    public void Start()
    {
        if (_udp is not null)
            return;

        try
        {
            var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, _discoveryPort));
            try
            {
                udp.JoinMulticastGroup(IPAddress.Parse(DefaultMulticastAddress));
            }
            catch
            {
                // Broadcast still works even if multicast join fails on a machine with no active LAN NIC.
            }

            _udp = udp;
            _listenTask = Task.Run(() => ListenLoopAsync(udp, _cts.Token));
            Log.ZLogInformation($"LAN discovery beacon listening on UDP {_discoveryPort} for service {_service}");
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Could not start LAN discovery beacon on UDP {_discoveryPort}");
        }
    }

    private async Task ListenLoopAsync(UdpClient udp, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var received = await udp.ReceiveAsync(cancellationToken);
                if (received.Buffer.Length is < 2 or > 2048)
                    continue;

                var probe = JsonSerializer.Deserialize<ProbePacket>(received.Buffer, JsonOptions);
                if (probe is null
                    || !string.Equals(probe.Type, "probe", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(probe.Service, _service, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Require at least 8 hex chars of certificate fingerprint to match before answering.
                var fpPrefix = (probe.FpPrefix ?? "").Trim().ToLowerInvariant();
                if (fpPrefix.Length < 8 || !_fingerprint.StartsWith(fpPrefix, StringComparison.Ordinal))
                    continue;

                var (name, port, lanHosts) = _getAdvertisement();
                var reply = new ReplyPacket
                {
                    Type = "reply",
                    Service = _service,
                    Name = name,
                    Fp = _fingerprint,
                    Port = port,
                    Hosts = lanHosts.ToList(),
                    Nonce = probe.Nonce ?? "",
                };
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply, JsonOptions));
                await udp.SendAsync(bytes, received.RemoteEndPoint, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.ZLogDebug(ex, $"LAN discovery receive error");
            }
        }
    }

    /// <summary>Sends a UDP LAN discovery probe and waits up to <paramref name="timeout"/> for a matching server reply.</summary>
    public static async Task<LanDiscoveryReply?> ProbeAsync(
        string service,
        string fingerprintPrefix,
        TimeSpan timeout,
        int discoveryPort = DefaultPort,
        IPAddress? targetAddress = null,
        CancellationToken cancellationToken = default)
    {
        var nonce = Guid.NewGuid().ToString("N")[..12];
        var probe = new ProbePacket
        {
            Type = "probe",
            Service = service,
            FpPrefix = fingerprintPrefix.Trim().ToLowerInvariant(),
            Nonce = nonce,
        };
        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(probe, JsonOptions));

        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

        if (targetAddress is not null)
        {
            await udp.SendAsync(payload, new IPEndPoint(targetAddress, discoveryPort), cancellationToken);
        }
        else
        {
            try { await udp.SendAsync(payload, new IPEndPoint(IPAddress.Broadcast, discoveryPort), cancellationToken); }
            catch { /* ignore broadcast failure */ }
            try { await udp.SendAsync(payload, new IPEndPoint(IPAddress.Parse(DefaultMulticastAddress), discoveryPort), cancellationToken); }
            catch { /* ignore multicast failure */ }
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        while (!timeoutCts.IsCancellationRequested)
        {
            try
            {
                var received = await udp.ReceiveAsync(timeoutCts.Token);
                var reply = JsonSerializer.Deserialize<ReplyPacket>(received.Buffer, JsonOptions);
                if (reply is null
                    || !string.Equals(reply.Type, "reply", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(reply.Service, service, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(reply.Nonce, nonce, StringComparison.Ordinal))
                    continue;

                var hosts = new List<string>();
                if (reply.Hosts is not null)
                    hosts.AddRange(reply.Hosts.Where(h => !string.IsNullOrWhiteSpace(h)));

                // Always include the actual responding IP:port as a candidate in case NIC enumeration missed it.
                if (reply.Port > 0)
                {
                    var senderHost = $"{received.RemoteEndPoint.Address}:{reply.Port}";
                    if (!hosts.Contains(senderHost, StringComparer.OrdinalIgnoreCase))
                        hosts.Insert(0, senderHost);
                }

                return new LanDiscoveryReply(reply.Service, reply.Name, reply.Fp, reply.Port, hosts, reply.Nonce);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Ignore malformed packets from unrelated traffic.
            }
        }

        return null;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _udp?.Dispose(); }
        catch { /* best effort */ }
        _udp = null;
        _cts.Dispose();
    }
}

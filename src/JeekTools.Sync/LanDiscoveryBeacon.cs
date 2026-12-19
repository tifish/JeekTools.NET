using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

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
/// Zero-idle-traffic, NativeAOT-compatible UDP LAN auto-discovery responder (and client probe)
/// shared by Jeek apps (JeekPhoto, JeekMusic, etc.).
/// Sits completely silent until a paired client sends a small UDP probe containing the service
/// name and its server certificate fingerprint prefix (<c>fpPrefix</c>); only matching servers
/// reply via UDP unicast with their current LAN addresses and port, so DHCP IP changes recover
/// automatically without background broadcast spam or exposing unpaired servers.
/// </summary>
public sealed class LanDiscoveryBeacon : IDisposable
{
    public const int DefaultPort = 47821;
    public const string DefaultMulticastAddress = "239.255.74.75";

    private readonly string _service;
    private readonly string _fingerprint;
    private readonly Func<(string Name, int Port, IReadOnlyList<string> LanHosts)> _getAdvertisement;
    private readonly int _discoveryPort;
    private readonly Action<string, Exception?>? _onWarning;
    private readonly CancellationTokenSource _cts = new();
    private UdpClient? _udp;
    private Task? _listenTask;
    private int _disposed;

    public LanDiscoveryBeacon(
        string service,
        string certificateFingerprint,
        Func<(string Name, int Port, IReadOnlyList<string> LanHosts)> getAdvertisement,
        int discoveryPort = DefaultPort,
        Action<string, Exception?>? onWarning = null)
    {
        _service = service;
        _fingerprint = certificateFingerprint.Trim().ToLowerInvariant();
        _getAdvertisement = getAdvertisement;
        _discoveryPort = discoveryPort;
        _onWarning = onWarning;
    }

    public int DiscoveryPort => _discoveryPort;

    public bool IsListening => _udp is not null;

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0 || _udp is not null)
            return;

        UdpClient? udp = null;
        try
        {
            udp = new UdpClient(AddressFamily.InterNetwork);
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
            udp = null;
            _listenTask = Task.Run(() => ListenLoopAsync(_udp, _cts.Token));
        }
        catch (Exception ex)
        {
            udp?.Dispose();
            _onWarning?.Invoke($"Could not start LAN discovery beacon on UDP {_discoveryPort}", ex);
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

                var text = Encoding.UTF8.GetString(received.Buffer);
                var probe = JsonNode.Parse(text) as JsonObject;
                if (probe is null)
                    continue;

                var type = probe["type"]?.GetValue<string>() ?? "";
                var service = probe["service"]?.GetValue<string>() ?? "";
                if (!string.Equals(type, "probe", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(service, _service, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Require at least 8 hex chars of certificate fingerprint to match before answering.
                var fpPrefix = (probe["fpPrefix"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
                if (fpPrefix.Length < 8 || !_fingerprint.StartsWith(fpPrefix, StringComparison.Ordinal))
                    continue;

                var nonce = probe["nonce"]?.GetValue<string>() ?? "";
                var (name, port, lanHosts) = _getAdvertisement();
                var hostsArray = new JsonArray();
                foreach (var h in lanHosts)
                    hostsArray.Add((JsonNode?)JsonValue.Create(h));

                var reply = new JsonObject
                {
                    ["type"] = "reply",
                    ["service"] = _service,
                    ["name"] = name,
                    ["fp"] = _fingerprint,
                    ["port"] = port,
                    ["hosts"] = hostsArray,
                    ["nonce"] = nonce,
                };
                var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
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
            catch
            {
                // Ignore malformed packets from unrelated network traffic.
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
        var probe = new JsonObject
        {
            ["type"] = "probe",
            ["service"] = service,
            ["fpPrefix"] = fingerprintPrefix.Trim().ToLowerInvariant(),
            ["nonce"] = nonce,
        };
        var payload = Encoding.UTF8.GetBytes(probe.ToJsonString());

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
                var text = Encoding.UTF8.GetString(received.Buffer);
                var reply = JsonNode.Parse(text) as JsonObject;
                if (reply is null)
                    continue;

                var type = reply["type"]?.GetValue<string>() ?? "";
                var replyService = reply["service"]?.GetValue<string>() ?? "";
                var replyNonce = reply["nonce"]?.GetValue<string>() ?? "";
                var replyFp = reply["fp"]?.GetValue<string>() ?? "";
                var expectedPrefix = fingerprintPrefix.Trim();
                if (!string.Equals(type, "reply", StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(replyService, service, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(replyNonce, nonce, StringComparison.Ordinal))
                    continue;
                if (expectedPrefix.Length > 0
                    && !replyFp.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                var hosts = new List<string>();
                if (reply["hosts"] is JsonArray hostsArr)
                {
                    foreach (var node in hostsArr)
                    {
                        var h = node?.GetValue<string>();
                        if (!string.IsNullOrWhiteSpace(h))
                            hosts.Add(h);
                    }
                }

                var port = reply["port"]?.GetValue<int>() ?? 0;
                if (port > 0)
                {
                    var senderHost = $"{received.RemoteEndPoint.Address}:{port}";
                    if (!hosts.Contains(senderHost, StringComparer.OrdinalIgnoreCase))
                        hosts.Insert(0, senderHost);
                }

                return new LanDiscoveryReply(
                    Service: replyService,
                    Name: reply["name"]?.GetValue<string>() ?? "",
                    Fingerprint: reply["fp"]?.GetValue<string>() ?? "",
                    Port: port,
                    Hosts: hosts,
                    Nonce: replyNonce);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                throw;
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { _cts.Cancel(); }
        catch { /* best effort */ }
        try { _udp?.Dispose(); }
        catch { /* best effort */ }
        _udp = null;
        _cts.Dispose();
    }
}

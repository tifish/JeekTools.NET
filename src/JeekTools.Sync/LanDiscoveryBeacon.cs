using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace JeekTools.Sync;

/// <summary>LAN discovery response payload returned by <see cref="LanDiscoveryBeacon.ProbeAsync"/>.</summary>
public sealed record LanDiscoveryReply(
    string Service,
    string Name,
    string Fingerprint,
    int Port,
    IReadOnlyList<string> Hosts,
    string Nonce);

/// <summary>Unpaired LAN server discovered via <see cref="LanDiscoveryBeacon.DiscoverAsync"/>.</summary>
public sealed record LanDiscoveredServer(
    string Service,
    string ServerId,
    string Name,
    string Fingerprint,
    int Port,
    IReadOnlyList<string> Hosts,
    string Nonce);

/// <summary>
/// Zero-idle-traffic, NativeAOT-compatible UDP LAN discovery responder (and client probe)
/// shared by Jeek apps (JeekPhoto, JeekMusic, etc.).
/// Supports both:
/// <list type="number">
/// <item>Paired-device IP recovery (<c>type="probe"</c> with <c>fpPrefix</c> >= 8 hex chars) so DHCP IP changes recover automatically without background broadcast spam.</item>
/// <item>Unpaired LAN server discovery (<c>type="discover"</c>, local LAN addresses only, enabled when constructed with <c>serverId</c> advertisement) for user-confirmed LAN pairing.</item>
/// </list>
/// </summary>
public sealed class LanDiscoveryBeacon : IDisposable
{
    public const int DefaultPort = 47821;
    public const string DefaultMulticastAddress = "239.255.74.75";

    private readonly string _service;
    private readonly string _fingerprint;
    private readonly Func<(string? ServerId, string Name, int Port, IReadOnlyList<string> LanHosts)> _getAdvertisement;
    private readonly bool _allowUnpairedDiscovery;
    private readonly int _discoveryPort;
    private readonly int _secondaryDiscoveryPort;
    private readonly Action<string, Exception?>? _onWarning;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<UdpClient> _sockets = [];
    private readonly List<Task> _listenTasks = [];
    private int _disposed;

    /// <summary>
    /// Creates a beacon supporting paired-device <c>probe</c> recovery only.
    /// </summary>
    public LanDiscoveryBeacon(
        string service,
        string certificateFingerprint,
        Func<(string Name, int Port, IReadOnlyList<string> LanHosts)> getAdvertisement,
        int discoveryPort = DefaultPort,
        Action<string, Exception?>? onWarning = null)
        : this(
            service,
            certificateFingerprint,
            () =>
            {
                var ad = getAdvertisement();
                return ((string?)null, ad.Name, ad.Port, ad.LanHosts);
            },
            allowUnpairedDiscovery: false,
            discoveryPort: discoveryPort,
            secondaryDiscoveryPort: 0,
            onWarning: onWarning)
    {
    }

    /// <summary>
    /// Creates a beacon supporting both paired-device <c>probe</c> recovery and unpaired local
    /// LAN <c>discover</c> replies (with <c>serverId</c> and <c>lanPairing: true</c>).
    /// </summary>
    public LanDiscoveryBeacon(
        string service,
        string certificateFingerprint,
        Func<(string ServerId, string Name, int Port, IReadOnlyList<string> LanHosts)> getAdvertisement,
        int discoveryPort = DefaultPort,
        int secondaryDiscoveryPort = 0,
        Action<string, Exception?>? onWarning = null)
        : this(
            service,
            certificateFingerprint,
            () =>
            {
                var ad = getAdvertisement();
                return ((string?)ad.ServerId, ad.Name, ad.Port, ad.LanHosts);
            },
            allowUnpairedDiscovery: true,
            discoveryPort: discoveryPort,
            secondaryDiscoveryPort: secondaryDiscoveryPort,
            onWarning: onWarning)
    {
    }

    private LanDiscoveryBeacon(
        string service,
        string certificateFingerprint,
        Func<(string? ServerId, string Name, int Port, IReadOnlyList<string> LanHosts)> getAdvertisement,
        bool allowUnpairedDiscovery,
        int discoveryPort,
        int secondaryDiscoveryPort,
        Action<string, Exception?>? onWarning)
    {
        _service = service;
        _fingerprint = certificateFingerprint.Trim().ToLowerInvariant();
        _getAdvertisement = getAdvertisement;
        _allowUnpairedDiscovery = allowUnpairedDiscovery;
        _discoveryPort = discoveryPort;
        _secondaryDiscoveryPort = secondaryDiscoveryPort > 0 && secondaryDiscoveryPort != discoveryPort
            ? secondaryDiscoveryPort
            : 0;
        _onWarning = onWarning;
    }

    public int DiscoveryPort => _discoveryPort;

    public int SecondaryDiscoveryPort => _secondaryDiscoveryPort;

    public bool IsListening => _sockets.Count > 0;

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0 || _sockets.Count > 0)
            return;

        StartListener(_discoveryPort, joinMulticast: true);
        if (_secondaryDiscoveryPort > 0)
            StartListener(_secondaryDiscoveryPort, joinMulticast: false);
    }

    private void StartListener(int port, bool joinMulticast)
    {
        UdpClient? udp = null;
        try
        {
            udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            if (joinMulticast)
            {
                try
                {
                    udp.JoinMulticastGroup(IPAddress.Parse(DefaultMulticastAddress));
                }
                catch
                {
                    // Broadcast/unicast still works even if multicast join fails on a machine with no active LAN NIC.
                }
            }

            _sockets.Add(udp);
            var active = udp;
            udp = null;
            _listenTasks.Add(Task.Run(() => ListenLoopAsync(active, _cts.Token)));
        }
        catch (Exception ex)
        {
            udp?.Dispose();
            _onWarning?.Invoke($"Could not start LAN discovery beacon on UDP {port}", ex);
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
                if (!string.Equals(service, _service, StringComparison.OrdinalIgnoreCase))
                    continue;

                var nonce = probe["nonce"]?.GetValue<string>() ?? "";
                if (nonce.Length > 64)
                    nonce = nonce[..64];

                if (string.Equals(type, "probe", StringComparison.OrdinalIgnoreCase))
                {
                    // Require at least 8 hex chars of certificate fingerprint to match before answering.
                    var fpPrefix = (probe["fpPrefix"]?.GetValue<string>() ?? "").Trim().ToLowerInvariant();
                    if (fpPrefix.Length < 8 || !_fingerprint.StartsWith(fpPrefix, StringComparison.Ordinal))
                        continue;

                    var (_, name, port, lanHosts) = _getAdvertisement();
                    var reply = BuildReplyObject("reply", serverId: null, name, port, lanHosts, nonce, includeLanPairing: false);
                    var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
                    await udp.SendAsync(bytes, received.RemoteEndPoint, cancellationToken);
                }
                else if (_allowUnpairedDiscovery && string.Equals(type, "discover", StringComparison.OrdinalIgnoreCase))
                {
                    if (!LanNetworkGuard.IsLocalAddress(received.RemoteEndPoint.Address))
                        continue;

                    var (serverId, name, port, lanHosts) = _getAdvertisement();
                    var reply = BuildReplyObject("discover_reply", serverId, name, port, lanHosts, nonce, includeLanPairing: true);
                    var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
                    await udp.SendAsync(bytes, received.RemoteEndPoint, cancellationToken);
                }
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

    private JsonObject BuildReplyObject(
        string replyType,
        string? serverId,
        string name,
        int port,
        IReadOnlyList<string> lanHosts,
        string nonce,
        bool includeLanPairing)
    {
        var hostsArray = new JsonArray();
        foreach (var h in lanHosts)
            hostsArray.Add((JsonNode?)JsonValue.Create(h));

        var reply = new JsonObject
        {
            ["type"] = replyType,
            ["service"] = _service,
            ["name"] = name,
            ["fp"] = _fingerprint,
            ["port"] = port,
            ["hosts"] = hostsArray,
            ["nonce"] = nonce,
        };
        if (!string.IsNullOrWhiteSpace(serverId))
            reply["serverId"] = serverId;
        if (includeLanPairing)
            reply["lanPairing"] = true;
        return reply;
    }

    /// <summary>Sends a UDP LAN discovery probe for a paired server and waits up to <paramref name="timeout"/> for a matching reply.</summary>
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

        await SendProbeAsync(udp, payload, discoveryPort, targetAddress, cancellationToken);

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
                    Fingerprint: replyFp,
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

    /// <summary>Sends a LAN <c>discover</c> probe and collects all matching servers replying within <paramref name="timeout"/>.</summary>
    public static async Task<IReadOnlyList<LanDiscoveredServer>> DiscoverAsync(
        string service,
        TimeSpan timeout,
        int discoveryPort = DefaultPort,
        IPAddress? targetAddress = null,
        CancellationToken cancellationToken = default)
    {
        var nonce = Guid.NewGuid().ToString("N")[..12];
        var payload = Encoding.UTF8.GetBytes(new JsonObject
        {
            ["type"] = "discover",
            ["service"] = service,
            ["nonce"] = nonce,
        }.ToJsonString());

        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

        await SendProbeAsync(udp, payload, discoveryPort, targetAddress, cancellationToken);

        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadlineCts.CancelAfter(timeout);

        var discovered = new Dictionary<string, LanDiscoveredServer>(StringComparer.OrdinalIgnoreCase);
        while (!deadlineCts.IsCancellationRequested)
        {
            try
            {
                var received = await udp.ReceiveAsync(deadlineCts.Token);
                var node = JsonNode.Parse(Encoding.UTF8.GetString(received.Buffer)) as JsonObject;
                if (node is null)
                    continue;
                if (!string.Equals(node["type"]?.GetValue<string>(), "discover_reply", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.Equals(node["service"]?.GetValue<string>(), service, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.Equals(node["nonce"]?.GetValue<string>(), nonce, StringComparison.Ordinal))
                    continue;

                var fp = (node["fp"]?.GetValue<string>() ?? "").Trim().ToUpperInvariant();
                var port = node["port"]?.GetValue<int>() ?? 0;
                if (!MeshTrust.IsValidHex64(fp) || port is <= 0 or > 65535)
                    continue;

                var serverId = (node["serverId"]?.GetValue<string>() ?? "").Trim();
                var name = (node["name"]?.GetValue<string>() ?? "").Trim();
                var hosts = new List<string> { $"{received.RemoteEndPoint.Address}:{port}" };
                if (node["hosts"] is JsonArray arr)
                {
                    foreach (var item in arr)
                    {
                        var h = item?.GetValue<string>()?.Trim();
                        if (!string.IsNullOrEmpty(h) && !hosts.Contains(h, StringComparer.OrdinalIgnoreCase))
                            hosts.Add(h);
                    }
                }

                var key = serverId.Length > 0 ? serverId : fp;
                discovered[key] = new LanDiscoveredServer(service, serverId, name, fp, port, hosts, nonce);
                if (targetAddress is not null)
                    break;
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
                // Ignore malformed packets.
            }
        }

        return discovered.Values.ToList();
    }

    private static async Task SendProbeAsync(
        UdpClient udp,
        byte[] payload,
        int discoveryPort,
        IPAddress? targetAddress,
        CancellationToken cancellationToken)
    {
        if (targetAddress is not null)
        {
            await udp.SendAsync(payload, new IPEndPoint(targetAddress, discoveryPort), cancellationToken);
            return;
        }

        var targets = new HashSet<IPAddress>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask is null)
                        continue;
                    var ip = ua.Address.GetAddressBytes();
                    var mask = ua.IPv4Mask.GetAddressBytes();
                    var bcast = new byte[4];
                    for (var i = 0; i < 4; i++)
                        bcast[i] = (byte)(ip[i] | ~mask[i]);
                    targets.Add(new IPAddress(bcast));
                }
            }
        }
        catch { /* best effort */ }

        targets.Add(IPAddress.Broadcast);
        targets.Add(IPAddress.Parse(DefaultMulticastAddress));

        foreach (var dest in targets)
        {
            try { await udp.SendAsync(payload, new IPEndPoint(dest, discoveryPort), cancellationToken); }
            catch { /* ignore unreachable interface */ }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { _cts.Cancel(); } catch { }
        foreach (var udp in _sockets)
        {
            try { udp.Dispose(); } catch { }
        }
        _sockets.Clear();
        _listenTasks.Clear();
        _cts.Dispose();
    }
}

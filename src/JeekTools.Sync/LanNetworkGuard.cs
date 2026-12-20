using System.Net;
using System.Net.Sockets;

namespace JeekTools.Sync;

/// <summary>
/// Helpers for classifying local LAN / loopback network addresses so LAN-only discovery and
/// confirmation pairing endpoints reject public/WAN callers.
/// </summary>
public static class LanNetworkGuard
{
    /// <summary>
    /// Returns true if <paramref name="address"/> belongs to loopback, RFC1918 private IPv4,
    /// IPv4 link-local (169.254.0.0/16), or IPv6 link-local / unique-local ranges.
    /// CGNAT (100.64.0.0/10) is intentionally excluded from LAN-only trust because ISPs and
    /// overlay VPNs allocate addresses in that range.
    /// </summary>
    public static bool IsLocalAddress(IPAddress? address)
    {
        if (address is null)
            return false;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address))
            return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal;
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;

        var b = address.GetAddressBytes();
        return b[0] == 10
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254);
    }

    /// <summary>Parses a <c>host:port</c> string and checks if the host is a local IP address.</summary>
    public static bool IsLocalHostPort(string? hostPort)
    {
        if (string.IsNullOrWhiteSpace(hostPort))
            return false;
        var trimmed = hostPort.Trim();
        var colon = trimmed.LastIndexOf(':');
        if (colon <= 0)
            return false;
        var host = trimmed[..colon].Trim('[', ']');
        return IPAddress.TryParse(host, out var ip) && IsLocalAddress(ip);
    }
}

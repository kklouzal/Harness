using System.Net;
using System.Net.Sockets;

// web_fetch runs inside Core, which can reach the database, cluster services and
// the node network. Only globally routable unicast destinations are admitted. The
// decision is made on resolved addresses, never on host names, and the HTTP handler
// connects to exactly the address that passed (see WebFetchService.ConnectAsync).
internal static class WebFetchAddressPolicy
{
    private static readonly IPNetwork[] BlockedIPv4 =
    [
        IPNetwork.Parse("0.0.0.0/8"),        // "this network", unspecified
        IPNetwork.Parse("10.0.0.0/8"),       // RFC 1918 private
        IPNetwork.Parse("100.64.0.0/10"),    // RFC 6598 shared address space (CGNAT)
        IPNetwork.Parse("127.0.0.0/8"),      // loopback
        IPNetwork.Parse("169.254.0.0/16"),   // link-local, including 169.254.169.254 metadata
        IPNetwork.Parse("172.16.0.0/12"),    // RFC 1918 private
        IPNetwork.Parse("192.0.0.0/24"),     // IETF protocol assignments
        IPNetwork.Parse("192.0.2.0/24"),     // TEST-NET-1
        IPNetwork.Parse("192.88.99.0/24"),   // deprecated 6to4 relay anycast
        IPNetwork.Parse("192.168.0.0/16"),   // RFC 1918 private
        IPNetwork.Parse("198.18.0.0/15"),    // benchmarking
        IPNetwork.Parse("198.51.100.0/24"),  // TEST-NET-2
        IPNetwork.Parse("203.0.113.0/24"),   // TEST-NET-3
        IPNetwork.Parse("224.0.0.0/4"),      // multicast
        IPNetwork.Parse("240.0.0.0/4")       // reserved, including 255.255.255.255 broadcast
    ];

    // IPv6 is an allow-list: only 2000::/3 global unicast, minus its special-purpose
    // blocks. Loopback, unspecified, ULA fc00::/7, link-local fe80::/10, site-local,
    // multicast ff00::/8, discard 100::/64 and the IPv4-compatible ::/96 all fall
    // outside it. Forms that embed an IPv4 destination are judged by that address.
    private static readonly IPNetwork GlobalUnicast = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] BlockedGlobalIPv6 =
    [
        IPNetwork.Parse("2001::/23"),        // IETF protocol assignments, including Teredo 2001::/32
        IPNetwork.Parse("2001:db8::/32"),    // documentation
        IPNetwork.Parse("3fff::/20")         // documentation (RFC 9637)
    ];
    private static readonly IPNetwork Nat64 = IPNetwork.Parse("64:ff9b::/96");
    private static readonly IPNetwork SixToFour = IPNetwork.Parse("2002::/16");

    // Owner-approved LAN reach (an MCP server's allowPrivateNetwork): loopback, RFC 1918, CGNAT
    // and IPv6 unique-local addresses. Link-local (including cloud metadata 169.254.169.254),
    // multicast, unspecified and reserved ranges stay refused.
    private static readonly IPNetwork[] PrivateIPv4 =
    [
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16")
    ];
    private static readonly IPNetwork UniqueLocal = IPNetwork.Parse("fc00::/7");

    internal static bool IsPrivateNetwork(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && address.IsIPv4MappedToIPv6)
            return IsPrivateNetwork(address.MapToIPv4());
        return address.AddressFamily == AddressFamily.InterNetwork
            ? PrivateIPv4.Any(network => network.Contains(address))
            : address.AddressFamily == AddressFamily.InterNetworkV6
              && (IPAddress.IPv6Loopback.Equals(address) || UniqueLocal.Contains(address));
    }

    internal static bool IsPublic(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return !BlockedIPv4.Any(network => network.Contains(address));
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        if (address.IsIPv4MappedToIPv6) return IsPublic(address.MapToIPv4());

        var bytes = address.GetAddressBytes();
        if (Nat64.Contains(address)) return IsPublic(new IPAddress(bytes.AsSpan(12, 4)));
        if (SixToFour.Contains(address)) return IsPublic(new IPAddress(bytes.AsSpan(2, 4)));
        return GlobalUnicast.Contains(address)
               && !BlockedGlobalIPv6.Any(network => network.Contains(address));
    }
}

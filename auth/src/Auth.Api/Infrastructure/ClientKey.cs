using System.Net;

namespace Auth.Api.Infrastructure;

/// <summary>
/// The key a rate limit counts a caller under: the client address, with an IPv6 address cut to its 64-bit prefix (a person owns a whole
/// /64, so changing the host part is not a new caller). No address at all (a test server) is one shared key.
/// Behind a proxy the address is the proxy's unless AUTH_TRUSTED_PROXIES names it (then the forwarded address is used); a forwarded-for
/// header from anyone else is ignored.
/// </summary>
public static class ClientKey
{
    public static string For(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }
}

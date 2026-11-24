using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Auth.Api.Infrastructure;

/// <summary>
/// The value of AUTH_TRUSTED_PROXIES: single addresses and networks in CIDR form (`172.16.0.0/12`, `fd00::/8`), comma-separated. The
/// proxies named here are the only ones whose X-Forwarded-For is believed; unset means nobody is trusted. A bad value is refused with a
/// message that names the variable and never quotes the value.
/// </summary>
public sealed class TrustedProxies
{
    private const string Refusal = "AUTH_TRUSTED_PROXIES must be a comma-separated list of IP addresses or networks such as 172.16.0.0/12";

    private TrustedProxies(List<IPAddress> addresses, List<IPNetwork> networks)
    {
        Addresses = addresses;
        Networks = networks;
    }

    public IReadOnlyList<IPAddress> Addresses { get; }

    public IReadOnlyList<IPNetwork> Networks { get; }

    public static bool TryParse(string? value, out TrustedProxies? proxies, out string? error)
    {
        var addresses = new List<IPAddress>();
        var networks = new List<IPNetwork>();
        foreach (var entry in (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var slash = entry.IndexOf('/');
            if (slash < 0)
            {
                if (!TryAddress(entry, out var address)) return Refuse(out proxies, out error);
                addresses.Add(address);
                continue;
            }
            if (!TryNetwork(entry[..slash], entry[(slash + 1)..], out var network)) return Refuse(out proxies, out error);
            networks.Add(network);
        }
        // a value that is not blank but names nothing (`,`) is a mistake, not "nobody": refuse it rather than guess
        if (addresses.Count + networks.Count == 0 && !string.IsNullOrWhiteSpace(value)) return Refuse(out proxies, out error);
        proxies = new TrustedProxies(addresses, networks);
        error = null;
        return true;
    }

    private static bool Refuse(out TrustedProxies? proxies, out string? error)
    {
        proxies = null;
        error = Refusal;
        return false;
    }

    // only the plain forms: four dotted numbers, or an IPv6 address with colons (so `10.1`, `167772161` and `0x7f.1`, which the parser also
    // reads, are typos here and not an address), and no scope id
    private static bool TryAddress(string text, out IPAddress address)
    {
        address = IPAddress.None;
        if (text.Contains('%') || !IPAddress.TryParse(text, out var parsed)) return false;
        var plain = parsed.AddressFamily == AddressFamily.InterNetworkV6 ? text.Contains(':') : text.Split('.').Length == 4 && text.All(c => c is '.' or (>= '0' and <= '9'));
        if (!plain) return false;
        address = parsed;
        return true;
    }

    // `172.20.0.5/12` is accepted as the network that address belongs to: the host bits are cleared before the network is made
    private static bool TryNetwork(string addressText, string prefixText, out IPNetwork network)
    {
        network = default;
        if (!TryAddress(addressText, out var address)) return false;
        if (!int.TryParse(prefixText, NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)) return false;
        var bits = address.AddressFamily switch { AddressFamily.InterNetwork => 32, AddressFamily.InterNetworkV6 => 128, _ => 0 };
        // a network wider than a /8 (IPv4) or a /16 (IPv6) is "everybody", not a proxy: `0.0.0.0/0` would let any caller choose its own bucket
        var narrowest = bits == 32 ? 8 : 16;
        if (bits == 0 || prefix > bits || prefix < narrowest) return false;
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var kept = Math.Clamp(prefix - (i * 8), 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - kept));
        }
        network = new IPNetwork(new IPAddress(bytes), prefix);
        return true;
    }
}

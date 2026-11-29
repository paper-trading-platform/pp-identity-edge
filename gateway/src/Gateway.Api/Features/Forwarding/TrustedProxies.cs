using System.Net;
using System.Net.Sockets;

namespace Gateway.Api.Features.Forwarding;

/// <summary>
/// The value of `Gateway:TrustedProxies`: single addresses and networks in CIDR form (`172.30.0.0/24`, `fd00::/8`), comma-separated. Only a
/// connection from one of these may say, in X-Forwarded-For, who the client is (E12.5). Empty or unset means nobody is trusted. A bad value
/// is refused with a message that names the setting and never quotes the value.
/// </summary>
public sealed class TrustedProxies
{
    private const string Refusal = "Gateway:TrustedProxies must be a comma-separated list of IP addresses or networks such as 172.30.0.0/24";

    private readonly List<IPNetwork> _networks;

    private TrustedProxies(List<IPNetwork> networks) => _networks = networks;

    public static TrustedProxies None { get; } = new([]);

    public static bool TryParse(string? value, out TrustedProxies? proxies, out string? error)
    {
        var networks = new List<IPNetwork>();
        foreach (var entry in (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var slash = entry.IndexOf('/');
            if (slash < 0)
            {
                if (!ClientAddress.TryParseAddress(entry, out var address)) return Refuse(out proxies, out error);
                networks.Add(new IPNetwork(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128));
                continue;
            }
            if (!TryNetwork(entry[..slash], entry[(slash + 1)..], out var network)) return Refuse(out proxies, out error);
            networks.Add(network);
        }
        // a value that names nothing (`,`) is a typo that would silently trust nobody
        if (networks.Count == 0 && !string.IsNullOrWhiteSpace(value)) return Refuse(out proxies, out error);
        proxies = new TrustedProxies(networks);
        error = null;
        return true;
    }

    // `172.30.0.5/16` is the network that address belongs to (host bits cleared, as auth does, so one value serves both services). A network
    // wider than a /8 (IPv4) or a /16 (IPv6) is "everybody", not a proxy: `0.0.0.0/0` would let any caller choose its own address.
    private static bool TryNetwork(string addressText, string prefixText, out IPNetwork network)
    {
        network = default;
        if (!ClientAddress.TryParseAddress(addressText, out var address)) return false;
        if (!int.TryParse(prefixText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var prefix)) return false;
        var bits = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var narrowest = bits == 32 ? 8 : 16;
        if (prefix > bits || prefix < narrowest) return false;
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
        {
            var kept = Math.Clamp(prefix - (i * 8), 0, 8);
            bytes[i] &= (byte)(0xFF << (8 - kept));
        }
        network = new IPNetwork(new IPAddress(bytes), prefix);
        return true;
    }

    private static bool Refuse(out TrustedProxies? proxies, out string? error)
    {
        proxies = null;
        error = Refusal;
        return false;
    }

    /// <summary>True when the (normalised) address is one of the proxies.</summary>
    public bool Contains(IPAddress address) => _networks.Any(n => n.Contains(ClientAddress.Normalise(address)));
}

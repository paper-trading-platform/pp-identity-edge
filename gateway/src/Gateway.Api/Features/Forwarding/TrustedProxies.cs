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
            if (!ClientAddress.TryParseAddress(entry[..slash], out var baseAddress)
                || !int.TryParse(entry[(slash + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var prefix)
                || prefix > (baseAddress.AddressFamily == AddressFamily.InterNetwork ? 32 : 128))
            {
                return Refuse(out proxies, out error);
            }
            try
            {
                networks.Add(new IPNetwork(baseAddress, prefix));
            }
            catch (ArgumentException)
            {
                return Refuse(out proxies, out error); // host bits set, as in 10.0.0.1/8
            }
        }
        proxies = new TrustedProxies(networks);
        error = null;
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

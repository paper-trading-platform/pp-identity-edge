using System.Net;

namespace Gateway.Api.Features.Forwarding;

/// <summary>
/// Who the client is, for the backends (E12.5). A connection that is not a trusted proxy is the client itself, whatever its headers say. A
/// trusted proxy may say who its client is in X-Forwarded-For: the list is scanned from the right, entries that are trusted proxies
/// themselves are skipped and the first other entry is the client (if every entry is trusted, the leftmost is). Only entries added by
/// proxies we trust are believed, so a forged start of the list is never reached. A header that is empty, longer than 20 entries or has
/// an entry that is not an IP address is ignored as a whole, and the connection's address is the client.
/// </summary>
public static class ClientAddress
{
    public const int MaxEntries = 20;

    public static IPAddress? Resolve(IPAddress? peer, IReadOnlyList<string> headerLines, TrustedProxies trusted)
    {
        if (peer is null) return null;
        peer = Normalise(peer);
        if (!trusted.Contains(peer)) return peer;
        // a header that cannot be a list of at most 20 addresses is refused before it is taken apart
        var total = 0;
        foreach (var line in headerLines) total += line.Length;
        if (total > MaxEntries * 46) return peer;
        var entries = new List<IPAddress>();
        foreach (var line in headerLines)
        {
            foreach (var part in line.Split(','))
            {
                if (!TryParseAddress(part.Trim(), out var address)) return peer; // one bad entry spoils the whole header
                entries.Add(address);
                if (entries.Count > MaxEntries) return peer;
            }
        }
        if (entries.Count == 0) return peer;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (!trusted.Contains(entries[i])) return entries[i];
        }
        return entries[0];
    }

    /// <summary>IPv4-mapped IPv6 addresses are the IPv4 address.</summary>
    internal static IPAddress Normalise(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    /// <summary>A plain IP address: four-part IPv4 or IPv6, no port, no brackets, no scope, no name, no shorthand.</summary>
    internal static bool TryParseAddress(string text, out IPAddress address)
    {
        address = IPAddress.None;
        if (text.Length == 0 || text.Length > 45 || text.Any(c => c is '[' or ']' or '%' or ' ')) return false;
        var v6 = text.Contains(':');
        if (!v6 && (text.Count(c => c == '.') != 3 || !text.All(c => c is '.' or (>= '0' and <= '9')))) return false; // four plain decimal parts
        if (!IPAddress.TryParse(text, out var parsed)) return false;
        address = Normalise(parsed);
        return true;
    }
}

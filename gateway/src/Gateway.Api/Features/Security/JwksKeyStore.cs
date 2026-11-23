using System.Security.Cryptography;
using Microsoft.IdentityModel.Tokens;

namespace Gateway.Api.Features.Security;

/// <summary>
/// Auth's public signing keys, fetched from the one configured URL and cached. A cache never lasts forever (a rotation would then break
/// every request): it is used for `cacheLifetime`, and a token whose `kid` is not in it makes the store look again, but at most once per
/// `minRefresh`, so a flood of random key ids cannot make the gateway hammer auth. A key is accepted only if it is an RSA signing key of at
/// least 2048 bits with a `kid`. If auth cannot be reached the last keys are kept for at most `MaxStale`, then there are none and every
/// token is refused (fail closed). Only the public members are read; nothing here logs a key or a token.
/// </summary>
public sealed class JwksKeyStore(string url, HttpClient http, TimeProvider clock, TimeSpan cacheLifetime, TimeSpan minRefresh, ILogger<JwksKeyStore> log)
{
    public static readonly TimeSpan MaxStale = TimeSpan.FromHours(1);
    private const int MaxKeys = 10;
    private const int MaxDocumentBytes = 64 * 1024;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile IReadOnlyList<SecurityKey> _keys = [];
    private DateTimeOffset _fetchedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _attemptedAt = DateTimeOffset.MinValue;

    /// <summary>The keys as of now, without any I/O: what the token validation uses.</summary>
    public IReadOnlyList<SecurityKey> Current => _keys;

    /// <summary>Makes sure the keys are fresh enough to judge a token with this `kid`; refetches when they are old or the `kid` is unknown.</summary>
    public async Task EnsureFreshAsync(string? kid, CancellationToken ct)
    {
        if (!NeedsRefresh(kid)) return;
        await _gate.WaitAsync(ct);
        try
        {
            if (!NeedsRefresh(kid)) return; // another request just did it
            _attemptedAt = clock.GetUtcNow();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                var bytes = await ReadLimitedAsync(response, ct);
                _keys = Parse(bytes);
                _fetchedAt = _attemptedAt;
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or System.Text.Json.JsonException or ArgumentException or FormatException)
            {
                if (e is TaskCanceledException && ct.IsCancellationRequested) throw;
                log.LogWarning("the key set of auth could not be fetched ({Type})", e.GetType().Name); // the type only: a message could name the address
                if (clock.GetUtcNow() - _fetchedAt > MaxStale) _keys = [];
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool NeedsRefresh(string? kid)
    {
        var now = clock.GetUtcNow();
        if (now - _attemptedAt < minRefresh) return false; // never more often than this, whatever the reason
        if (_keys.Count == 0) return true;
        if (now - _fetchedAt >= cacheLifetime) return true;
        return kid is not null && !_keys.Any(k => k.KeyId == kid);
    }

    private static async Task<byte[]> ReadLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxDocumentBytes) throw new InvalidOperationException("the key set is too large");
        }
        return buffer.ToArray();
    }

    internal static IReadOnlyList<SecurityKey> Parse(byte[] json)
    {
        var set = new JsonWebKeySet(System.Text.Encoding.UTF8.GetString(json));
        var keys = new List<SecurityKey>();
        foreach (var jwk in set.Keys)
        {
            if (keys.Count >= MaxKeys) break;
            if (jwk.Kty != "RSA" || string.IsNullOrEmpty(jwk.Kid) || string.IsNullOrEmpty(jwk.N) || string.IsNullOrEmpty(jwk.E)) continue;
            if (jwk.Use is not null && jwk.Use != "sig") continue;
            if (jwk.Alg is not null && jwk.Alg != SecurityAlgorithms.RsaSha256) continue;
            var modulus = Base64UrlEncoder.DecodeBytes(jwk.N);
            if (modulus.Length * 8 < 2048) continue; // a weak key is no key
            keys.Add(new RsaSecurityKey(new RSAParameters { Modulus = modulus, Exponent = Base64UrlEncoder.DecodeBytes(jwk.E) }) { KeyId = jwk.Kid });
        }
        return keys;
    }
}

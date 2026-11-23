using System.Security.Cryptography;
using StackExchange.Redis;

namespace Auth.Api.Infrastructure;

/// <summary>
/// The stream tickets' home in Valkey: key `stream-ticket:&lt;ticket&gt;`, value the user id, 30 seconds, written in ONE command so a crash cannot
/// leave a ticket without an expiry. The stream gateway (E5.1) takes a ticket with GETDEL, so it works once. A per-user counter limits how
/// many tickets one user can ask for. Nothing here logs or returns a ticket, an address or the text of a Valkey error.
/// </summary>
public sealed class TicketStore(IConfiguration configuration) : IDisposable
{
    public const string KeyPrefix = "stream-ticket:";
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    // INCR the user's counter; the first one of a minute sets the 60 s expiry (and a counter that somehow has none gets one). Returns {count, ttl}.
    private const string RateScript = """
        local c = redis.call('INCR', KEYS[1])
        local ttl = redis.call('TTL', KEYS[1])
        if c == 1 or ttl < 0 then redis.call('EXPIRE', KEYS[1], 60) ttl = 60 end
        return {c, ttl}
        """;

    private readonly object _gate = new();
    private Task<ConnectionMultiplexer>? _connection;

    public bool Configured => !string.IsNullOrWhiteSpace(configuration["AUTH_REDIS_ADDR"]);

    /// <summary>`tk_` and 32 characters of [A-Za-z0-9] from the system's cryptographic generator, without modulo bias.</summary>
    public static string NewTicket()
    {
        Span<char> chars = stackalloc char[32];
        Span<byte> bytes = stackalloc byte[64];
        var filled = 0;
        while (filled < chars.Length)
        {
            RandomNumberGenerator.Fill(bytes);
            foreach (var b in bytes)
            {
                if (b >= 248) continue; // 248 = 4 * 62: the bytes above it would favour the first characters
                chars[filled++] = Alphabet[b % 62];
                if (filled == chars.Length) break;
            }
        }
        return "tk_" + new string(chars);
    }

    /// <summary>Counts one ticket request of the user; false (with the seconds to wait) when the minute's limit is used up.</summary>
    public async Task<(bool Allowed, int RetryAfterSeconds)> TryAcquireAsync(Guid userId, int limitPerMinute)
    {
        var db = (await ConnectAsync()).GetDatabase();
        var result = (RedisResult[])(await db.ScriptEvaluateAsync(RateScript, [(RedisKey)("rl:stream-ticket:" + userId)]))!;
        var count = (long)result[0];
        var ttl = (long)result[1];
        return (count <= limitPerMinute, (int)Math.Clamp(ttl, 1, 60));
    }

    /// <summary>Stores the ticket for this user for 30 seconds. False if the key already existed (a collision: the caller makes another).</summary>
    public async Task<bool> TryStoreAsync(string ticket, Guid userId)
    {
        var db = (await ConnectAsync()).GetDatabase();
        return await db.StringSetAsync(KeyPrefix + ticket, userId.ToString(), Lifetime, When.NotExists);
    }

    private Task<ConnectionMultiplexer> ConnectAsync()
    {
        lock (_gate)
        {
            if (_connection is { IsFaulted: false }) return _connection;
            var address = configuration["AUTH_REDIS_ADDR"];
            if (string.IsNullOrWhiteSpace(address)) throw new InvalidOperationException("the ticket store is not configured");
            var options = ConfigurationOptions.Parse(address);
            options.AbortOnConnectFail = false;
            options.ConnectTimeout = 2000;
            options.SyncTimeout = 2000;
            options.AsyncTimeout = 2000;
            options.ConnectRetry = 1;
            options.BacklogPolicy = BacklogPolicy.FailFast; // while Valkey is down a request fails at once instead of waiting for the timeout
            return _connection = ConnectionMultiplexer.ConnectAsync(options);
        }
    }

    public void Dispose()
    {
        if (_connection is { IsCompletedSuccessfully: true }) _connection.Result.Dispose();
    }
}

namespace Auth.Api.Infrastructure;

/// <summary>
/// At most N login attempts a minute per email, whatever the address they come from: the guard against one account being guessed at from
/// many addresses (the per-address limit cannot see that). Every attempt counts, whether it works or not, and for an unknown email too, so
/// the limiter cannot be used to tell whether an email exists. In memory and per instance, which is the whole deployment today.
/// Bounded: it tracks at most <see cref="MaxTracked"/> emails; when that many are live within one minute, an email it does not know yet
/// is turned away (429) instead of growing the table, while the ones it already counts keep their normal limit.
/// Attempts that are not even an address share one key ("invalid-address"), so junk cannot fill the table.
/// </summary>
public sealed class EmailRateLimiter(int limitPerMinute, TimeProvider clock)
{
    public const int MaxTracked = 50_000;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private readonly Dictionary<string, (DateTimeOffset Start, int Count)> _windows = new(StringComparer.Ordinal);

    /// <summary>True if this attempt may go on; false (with the time to wait) when the email is over its limit or the table is full.</summary>
    public bool TryAcquire(string key, out TimeSpan retryAfter)
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            if (_windows.TryGetValue(key, out var w) && now - w.Start < Window)
            {
                if (w.Count >= limitPerMinute)
                {
                    retryAfter = Window - (now - w.Start);
                    return false;
                }
                _windows[key] = (w.Start, w.Count + 1);
                retryAfter = TimeSpan.Zero;
                return true;
            }

            if (!_windows.ContainsKey(key) && _windows.Count >= MaxTracked)
            {
                Purge(now);
                if (_windows.Count >= MaxTracked)
                {
                    retryAfter = Window;
                    return false;
                }
            }
            _windows[key] = (now, 1);
            retryAfter = TimeSpan.Zero;
            return true;
        }
    }

    /// <summary>How many emails are tracked (for tests and metrics).</summary>
    public int Tracked
    {
        get
        {
            lock (_gate) return _windows.Count;
        }
    }

    private void Purge(DateTimeOffset now)
    {
        foreach (var key in _windows.Where(p => now - p.Value.Start >= Window).Select(p => p.Key).ToList()) _windows.Remove(key);
    }
}

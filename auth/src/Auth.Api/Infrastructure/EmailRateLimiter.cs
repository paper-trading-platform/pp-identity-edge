using System.Collections.Concurrent;

namespace Auth.Api.Infrastructure;

/// <summary>
/// At most N login attempts a minute per email, whatever the address they come from: the guard against one account being guessed at from
/// many addresses (the per-address limit cannot see that). Every attempt counts, whether it works or not, and for an unknown email too, so
/// the limiter cannot be used to tell whether an email exists. In memory and per instance, which is the whole deployment today.
/// </summary>
public sealed class EmailRateLimiter(int limitPerMinute, TimeProvider clock)
{
    private const int MaxTracked = 50_000; // a flood of different emails must not grow this without bound
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, (DateTimeOffset Start, int Count)> _windows = new(StringComparer.Ordinal);

    /// <summary>True if this attempt may go on; false (with the time to wait) when the email is over its limit.</summary>
    public bool TryAcquire(string key, out TimeSpan retryAfter)
    {
        var now = clock.GetUtcNow();
        if (_windows.Count > MaxTracked) Purge(now);
        var allowed = true;
        var wait = TimeSpan.Zero;
        _windows.AddOrUpdate(
            key,
            _ => (now, 1),
            (_, w) =>
            {
                if (now - w.Start >= Window) return (now, 1);
                if (w.Count >= limitPerMinute)
                {
                    allowed = false;
                    wait = Window - (now - w.Start);
                    return w;
                }
                return (w.Start, w.Count + 1);
            });
        retryAfter = wait;
        return allowed;
    }

    private void Purge(DateTimeOffset now)
    {
        foreach (var (key, w) in _windows)
        {
            if (now - w.Start >= Window) _windows.TryRemove(key, out _);
        }
    }
}

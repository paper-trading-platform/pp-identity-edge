namespace Auth.Api.Infrastructure;

/// <summary>
/// Limits how many password hashes run at once. An argon2id hash takes about 19 MiB and tens of milliseconds, so a burst from many
/// addresses would otherwise take gigabytes and starve the process; per-address rate limits cannot stop that. A caller that cannot get a
/// slot within <c>maxWait</c> is turned away (the endpoint answers 429), and the ones already running finish normally.
/// </summary>
public sealed class HashGate(int maxConcurrent, TimeSpan maxWait) : IDisposable
{
    private readonly SemaphoreSlim _slots = new(maxConcurrent, maxConcurrent);

    /// <summary>A lease to dispose when the hash is done, or null when no slot came free in time.</summary>
    public async Task<IDisposable?> EnterAsync(CancellationToken ct)
    {
        if (!await _slots.WaitAsync(maxWait, ct)) return null;
        return new Lease(_slots);
    }

    public void Dispose() => _slots.Dispose();

    private sealed class Lease(SemaphoreSlim slots) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) slots.Release();
        }
    }
}

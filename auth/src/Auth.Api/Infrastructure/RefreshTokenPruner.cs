using Auth.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Auth.Api.Infrastructure;

/// <summary>
/// Once an hour deletes refresh-token rows that expired more than a day ago. The day is kept so that the reuse of a token that has just
/// expired can still be told from an unknown token. Nothing it logs contains a row's content.
/// </summary>
public sealed class RefreshTokenPruner(IServiceScopeFactory scopes, TimeProvider clock, ILogger<RefreshTokenPruner> log) : BackgroundService
{
    public static readonly TimeSpan Grace = TimeSpan.FromDays(1);
    private static readonly TimeSpan Every = TimeSpan.FromHours(1);

    public static Task<int> PruneAsync(AuthDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - Grace;
        return db.RefreshTokens.Where(t => t.ExpiresAt < cutoff).ExecuteDeleteAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Every, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var deleted = await PruneAsync(scope.ServiceProvider.GetRequiredService<AuthDbContext>(), clock.GetUtcNow(), stoppingToken);
                    log.LogInformation("pruned {Count} expired refresh tokens", deleted);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log.LogWarning("pruning expired refresh tokens failed ({Type})", e.GetType().Name); // the type only: the message could hold a connection string
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }
}

using System.Globalization;
using Auth.Api.Infrastructure;
using Auth.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Auth.Api.Features.Stream.CreateTicket;

// POST /stream-ticket (contracts/openapi/auth.yaml, createStreamTicket; docs/wp/E1.6.md). Any valid access token. The ticket belongs to the
// `sub` of that verified token and to nothing the request says. It is stored in Valkey for 30 seconds in one command, and the stream
// gateway takes it with GETDEL, so it works once. The limit is per user. Fail closed: if the store cannot be reached, the answer is a
// plain 500 and no ticket (a ticket that was not stored must never be handed out). Nothing here logs a ticket.
public static class CreateTicket
{
    public static IEndpointRouteBuilder MapCreateTicket(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/stream-ticket", HandleAsync).RequireAuthenticated();
        return routes;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext http, AuthDbContext db, TicketStore store, IConfiguration configuration, TimeProvider clock, ILogger<TicketStore> log, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        var caller = http.GetPrincipal()!;

        var status = await db.Users.AsNoTracking().Where(u => u.Id == caller.UserId).Select(u => u.Status).FirstOrDefaultAsync(ct);
        if (status != "active")
        {
            http.Response.Headers.WWWAuthenticate = "Bearer";
            return Problems.Unauthorized(http, "urn:pptrade:problem:unauthorized", "Authentication is required");
        }

        var now = clock.GetUtcNow(); // before the store: the stated expiry is never later than the real one
        var limit = int.TryParse(configuration["AUTH_TICKET_RATE_PER_MINUTE"], out var n) && n > 0 ? n : 10;
        try
        {
            var (allowed, retryAfter) = await store.TryAcquireAsync(caller.UserId, limit);
            if (!allowed)
            {
                http.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
                return Results.Problem(type: "urn:pptrade:problem:too-many-requests", title: "Too many requests", statusCode: StatusCodes.Status429TooManyRequests, instance: http.Request.Path);
            }

            string ticket;
            var attempts = 0;
            do
            {
                ticket = TicketStore.NewTicket();
            }
            while (!await store.TryStoreAsync(ticket, caller.UserId) && ++attempts < 3); // a collision is astronomically unlikely, so this never loops twice in practice
            if (attempts >= 3) return Problems.Internal(http);

            var expiresAt = now + TicketStore.Lifetime;
            return Results.Json(
                new { ticket, expiresAt = expiresAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), expiresIn = (int)TicketStore.Lifetime.TotalSeconds },
                statusCode: StatusCodes.Status201Created);
        }
        catch (Exception e) when (e is StackExchange.Redis.RedisException or TimeoutException or InvalidOperationException or ArgumentException)
        {
            // the type only: the message of a Valkey error names the server address
            log.LogWarning("the ticket store failed ({Type}); no ticket was issued", e.GetType().Name);
            return Problems.Internal(http);
        }
    }
}

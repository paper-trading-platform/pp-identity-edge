using System.Text.Json;

namespace Gateway.Api.Features.Health;

// GET /health: one answer for every backend. Each is asked at the same time, with a short timeout, on its health path (`Metadata:HealthPath`
// of its cluster, `/healthz` by default). A backend whose health is on another port than its API names it in `Metadata:HealthAddress`
// (ingestion: its control API needs a token on every route, its ops port is open, E12.6); real requests never go there.
// The answer says only up or down: never an address, an error text or a backend's own response.
public static class BackendHealth
{
    public const string ClientName = "backend-health";
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    public static RouteHandlerBuilder MapBackendHealth(this IEndpointRouteBuilder routes) => routes.MapGet("/health", HandleAsync);

    private static async Task<IResult> HandleAsync(IConfiguration configuration, IHttpClientFactory clients, CancellationToken ct)
    {
        var checks = configuration.GetSection("ReverseProxy:Clusters").GetChildren()
            .Select(cluster => (Name: cluster.Key, Address: HealthAddressOf(cluster), Path: cluster["Metadata:HealthPath"] ?? "/healthz"))
            .ToArray();
        var client = clients.CreateClient(ClientName);
        var results = await Task.WhenAll(checks.Select(async check => (check.Name, Up: await IsUpAsync(client, check.Address, check.Path, ct))));

        var backends = results.OrderBy(r => r.Name, StringComparer.Ordinal).ToDictionary(r => r.Name, r => r.Up ? "up" : "down");
        var allUp = results.All(r => r.Up);
        return Results.Json(
            new { status = allUp ? "ok" : "degraded", backends },
            statusCode: allUp ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable,
            options: new JsonSerializerOptions(JsonSerializerDefaults.Web) { DictionaryKeyPolicy = null });
    }

    private static string? HealthAddressOf(IConfigurationSection cluster) =>
        cluster["Metadata:HealthAddress"] is { } own && !string.IsNullOrWhiteSpace(own) ? own : cluster["Destinations:d1:Address"];

    private static async Task<bool> IsUpAsync(HttpClient client, string? address, string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(address)) return false;
        try
        {
            using var response = await client.GetAsync(new Uri(new Uri(address), path), HttpCompletionOption.ResponseHeadersRead, ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or UriFormatException)
        {
            return false; // down, slow or misconfigured: all the same to the caller
        }
    }
}

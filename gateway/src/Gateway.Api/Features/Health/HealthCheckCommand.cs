namespace Gateway.Api.Features.Health;

/// <summary>
/// `Gateway.Api healthcheck`: asks this container's own /healthz and answers with the exit code (0 healthy, 1 not). It is the image's
/// HEALTHCHECK (there is no curl in the image). It asks `/healthz` (the gateway is alive), never `/health` (the backends), because one
/// backend that is down must not make the gateway unhealthy. It prints nothing.
/// </summary>
public static class HealthCheckCommand
{
    public static async Task<int> RunAsync(Func<string, string?> getenv)
    {
        var port = PortOf(getenv("ASPNETCORE_URLS"));
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            return (await http.GetAsync($"http://127.0.0.1:{port}/healthz")).IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return 1;
        }
    }

    /// <summary>The port of the first URL in ASPNETCORE_URLS, 8080 when there is none.</summary>
    public static string PortOf(string? urls) =>
        (urls ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Select(u => u.Split(':').LastOrDefault()?.TrimEnd('/')).FirstOrDefault(p => int.TryParse(p, out _)) ?? "8080";
}

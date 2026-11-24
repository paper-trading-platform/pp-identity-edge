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
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(4) }; // the probe is to this host, never through a proxy
            return (await http.GetAsync($"http://127.0.0.1:{port}/healthz")).IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception)
        {
            return 1; // whatever went wrong, the answer is "not healthy" and nothing is printed
        }
    }

    /// <summary>The port of the first http:// URL in ASPNETCORE_URLS (1 to 65535), 8080 when there is none.</summary>
    public static string PortOf(string? urls)
    {
        foreach (var url in (urls ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) continue;
            var last = url.Split(':').LastOrDefault()?.TrimEnd('/');
            if (int.TryParse(last, out var port) && port is >= 1 and <= 65535) return last!;
        }
        return "8080";
    }
}

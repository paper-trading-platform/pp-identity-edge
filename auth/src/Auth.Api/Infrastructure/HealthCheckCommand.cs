namespace Auth.Api.Infrastructure;

/// <summary>
/// `Auth.Api healthcheck`: asks this container's own /healthz and answers with the exit code (0 healthy, 1 not). It is the image's
/// HEALTHCHECK (there is no curl in the image). It prints nothing and touches no dependency: a database or Valkey that blinks must not make
/// the container unhealthy, so it asks only the process itself.
/// </summary>
public static class HealthCheckCommand
{
    public static async Task<int> RunAsync(Func<string, string?> getenv)
    {
        var urls = getenv("ASPNETCORE_URLS") ?? "";
        var port = urls.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(u => u.Split(':').LastOrDefault()?.TrimEnd('/')).FirstOrDefault(p => int.TryParse(p, out _)) ?? "8080";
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
}

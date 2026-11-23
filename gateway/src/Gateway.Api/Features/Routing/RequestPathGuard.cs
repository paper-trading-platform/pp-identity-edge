namespace Gateway.Api.Features.Routing;

/// <summary>A problem body (RFC 9457) written by the gateway itself.</summary>
public static class Problem
{
    public static async Task WriteAsync(HttpContext http, int status, string type, string title)
    {
        http.Response.Clear();
        http.Response.StatusCode = status;
        http.Response.ContentType = "application/problem+json";
        await http.Response.WriteAsync($"{{\"type\":\"{type}\",\"title\":\"{title}\",\"status\":{status}}}");
    }
}

/// <summary>
/// Refuses a request whose path has a dot segment (`.` or `..`, also percent-encoded), an encoded slash or backslash, or a backslash. No
/// route needs one, and each is a way to make an allowed prefix mean a different path once a backend (or the HTTP client between) decodes it.
/// </summary>
public static class RequestPathGuard
{
    public static IApplicationBuilder UseRequestPathGuard(this IApplicationBuilder app) =>
        app.Use(async (http, next) =>
        {
            if (IsSuspicious(http.Request.Path.Value ?? "", http.Request.Protocol))
            {
                await Problem.WriteAsync(http, StatusCodes.Status400BadRequest, "urn:pptrade:problem:validation", "The request path is not valid");
                return;
            }
            await next();
        });

    internal static bool IsSuspicious(string path, string _)
    {
        var lower = path.ToLowerInvariant();
        if (lower.Contains("%2f", StringComparison.Ordinal) || lower.Contains("%5c", StringComparison.Ordinal) || path.Contains('\\')) return true;
        foreach (var segment in lower.Split('/'))
        {
            var decoded = segment.Replace("%2e", ".", StringComparison.Ordinal);
            if (decoded is "." or "..") return true;
        }
        return false;
    }
}

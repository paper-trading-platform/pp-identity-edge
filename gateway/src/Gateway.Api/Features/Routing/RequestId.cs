using System.Text.RegularExpressions;

namespace Gateway.Api.Features.Routing;

/// <summary>
/// Every request has one `X-Request-Id`: the caller's if it is 8 to 64 of letters, digits, dot, underscore and hyphen, otherwise a new
/// random one, so a header can never put its own text into a log line or a backend. It is the id the backends receive, the one the caller
/// gets back (also on errors and preflights) and part of the log scope of the request.
/// </summary>
public static partial class RequestId
{
    public const string Header = "X-Request-Id";

    [GeneratedRegex("^[A-Za-z0-9._-]{8,64}$")]
    private static partial Regex Pattern();

    public static IApplicationBuilder UseRequestId(this IApplicationBuilder app) =>
        app.Use(async (http, next) =>
        {
            var supplied = http.Request.Headers[Header];
            var id = supplied.Count == 1 && supplied[0] is { } value && Pattern().IsMatch(value) ? value : Guid.NewGuid().ToString("N");
            http.Request.Headers[Header] = id; // what the proxy passes on
            http.TraceIdentifier = id;
            http.Response.OnStarting(() =>
            {
                http.Response.Headers[Header] = id; // set when the answer starts, so an error handler that clears headers cannot lose it
                return Task.CompletedTask;
            });
            var log = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Gateway.Request");
            using (log.BeginScope(new Dictionary<string, object> { ["RequestId"] = id })) await next();
        });
}

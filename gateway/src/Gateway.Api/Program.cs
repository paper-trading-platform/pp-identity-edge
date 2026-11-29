using Gateway.Api.Features.Cors;
using Gateway.Api.Features.Forwarding;
using Gateway.Api.Features.Health;
using Gateway.Api.Features.Routing;
using Gateway.Api.Features.Security;
using Yarp.ReverseProxy.Forwarder;
using Yarp.ReverseProxy.Transforms;

// `Gateway.Api healthcheck` asks this container's own /healthz (the image's HEALTHCHECK); the exit code is the answer and nothing is printed.
if (args.Length > 0 && args[0] == "healthcheck")
{
    return await HealthCheckCommand.RunAsync(Environment.GetEnvironmentVariable);
}

var builder = WebApplication.CreateBuilder(args);

// The proxies that may say who the client is (E12.5). A bad value stops the start; the message names the setting, never the value.
if (!TrustedProxies.TryParse(builder.Configuration["Gateway:TrustedProxies"], out var trustedProxies, out var trustedError))
{
    Console.Error.WriteLine("error: " + trustedError);
    return 2;
}

// The routes and the backends' addresses are configuration (appsettings.json, "ReverseProxy"); any of them can be set by an environment
// variable such as ReverseProxy__Clusters__auth__Destinations__d1__Address.
builder.Services.AddReverseProxy().LoadFromConfig(builder.Configuration.GetSection("ReverseProxy")).AddTransforms(context =>
{
    // the proxy's own X-Forwarded-* headers first; X-Forwarded-For is then replaced by the client address below (E12.5)
    context.UseDefaultForwarders = false;
    context.AddXForwarded(ForwardedTransformActions.Set);
    context.AddRequestTransform(transform =>
    {
        var client = ClientAddress.Resolve(transform.HttpContext.Connection.RemoteIpAddress, transform.HttpContext.Request.Headers["X-Forwarded-For"], trustedProxies!);
        transform.ProxyRequest.Headers.Remove("X-Forwarded-For"); // never the client's own value, never a chain
        if (client is not null) transform.ProxyRequest.Headers.TryAddWithoutValidation("X-Forwarded-For", client.ToString());
        // what a client says about identity or about the hop before the gateway is never passed on: the backends see the token and nothing else
        // (X-Forwarded-* are written by the proxy itself below, replacing any value the client sent)
        foreach (var name in transform.HttpContext.Request.Headers.Keys.Where(IsIdentityHeader).ToArray()) transform.ProxyRequest.Headers.Remove(name);
        return ValueTask.CompletedTask;
    });
});
builder.Services.AddHttpClient(BackendHealth.ClientName, client => client.Timeout = BackendHealth.Timeout);

// CORS: one origin, the dashboard's (Cors:DashboardOrigin). A bad value stops the start; none means no origin is allowed.
builder.Services.AddDashboardCors(builder.Configuration);

// Token and permission checks: each route names its policy, a route with none is refused (docs/wp/E12.2.md).
builder.Services.AddGatewaySecurity(builder.Configuration);

var app = builder.Build();

app.UseRequestId(); // first: every answer, errors and preflights included, carries the id
// An unexpected error is a plain problem: nothing about the backend, no exception text.
app.UseExceptionHandler(errors => errors.Run(async http => await Problem.WriteAsync(http, StatusCodes.Status500InternalServerError, "urn:pptrade:problem:internal", "Something went wrong")));
app.UseDashboardCors(); // a preflight is answered here and never forwarded
app.UseRequestPathGuard();
app.UseGatewaySecurity();

app.MapGet("/healthz", () => Results.Ok()).AllowAnonymous();
app.MapBackendHealth().AllowAnonymous();

// Anything no route matches is a plain 404 for everybody (and nothing is forwarded); without this the deny-by-default policy would answer 401 or 403.
app.MapFallback("{**path}", http => Problem.WriteAsync(http, StatusCodes.Status404NotFound, "urn:pptrade:problem:not-found", "There is nothing here")).AllowAnonymous();

app.MapReverseProxy(proxy =>
{
    // what the gateway itself says when a backend is down or too slow: a plain problem, nothing about the backend
    proxy.Use(async (context, next) =>
    {
        await next();
        if (context.Features.Get<IForwarderErrorFeature>() is { } error && !context.Response.HasStarted)
        {
            var timeout = error.Error == ForwarderError.RequestTimedOut;
            await Problem.WriteAsync(context, timeout ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway, "urn:pptrade:problem:bad-gateway", "The service is not available");
        }
    });
});

app.Run();
return 0;

public partial class Program
{
    private static bool IsIdentityHeader(string name) =>
        name.StartsWith("X-User-", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("X-Auth-", StringComparison.OrdinalIgnoreCase)
        || name.Equals("X-Internal-Token", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Forwarded", StringComparison.OrdinalIgnoreCase);
}

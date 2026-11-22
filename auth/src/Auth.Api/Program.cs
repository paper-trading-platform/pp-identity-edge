using System.Threading.RateLimiting;
using Auth.Api.Features.Accounts.Register;
using Auth.Api.Infrastructure;
using Auth.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;

// `Auth.Api migrate` applies the database migrations, seeds the admin user and exits.
if (args.Length > 0 && args[0] == "migrate")
{
    return await MigrateCommand.RunAsync(Environment.GetEnvironmentVariable, Console.Out, Console.Error);
}

var builder = WebApplication.CreateBuilder(args);

// The connection string is read when the first request needs it, from AUTH_DB_CONNECTION (environment only, never logged).
builder.Services.AddDbContext<AuthDbContext>((sp, options) =>
    options.UseNpgsql(sp.GetRequiredService<IConfiguration>()["AUTH_DB_CONNECTION"]));

// POST /register: a fixed window per client address, AUTH_REGISTER_RATE_PER_MINUTE requests a minute (default 10).
builder.Services.AddRateLimiter(options =>
{
    options.OnRejected = async (context, ct) =>
    {
        var retry = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? after : TimeSpan.FromMinutes(1);
        await Problems.TooManyRequestsAsync(context.HttpContext, retry);
    };
    options.AddPolicy("register", http =>
    {
        var limit = int.TryParse(http.RequestServices.GetRequiredService<IConfiguration>()["AUTH_REGISTER_RATE_PER_MINUTE"], out var n) && n > 0 ? n : 10;
        return RateLimitPartition.GetFixedWindowLimiter(
            ClientKey.For(http.Connection.RemoteIpAddress),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    });
});

// At most this many password hashes at once (each takes about 19 MiB), and a caller waits at most 5 seconds for a slot.
builder.Services.AddSingleton(sp => new HashGate(
    int.TryParse(sp.GetRequiredService<IConfiguration>()["AUTH_MAX_CONCURRENT_HASHES"], out var n) && n > 0 ? n : Math.Clamp(Environment.ProcessorCount, 1, 4),
    TimeSpan.FromSeconds(5)));

// The client address is the connection's, unless AUTH_TRUSTED_PROXIES lists the proxies (comma-separated IPs, such as the gateway) whose
// X-Forwarded-For is believed. With none listed the header is ignored, so nobody can pick their own rate-limit bucket.
builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor;
    options.ForwardLimit = 1;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    foreach (var proxy in (builder.Configuration["AUTH_TRUSTED_PROXIES"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        options.KnownProxies.Add(System.Net.IPAddress.Parse(proxy));
    }
});

var app = builder.Build();

if (string.IsNullOrWhiteSpace(app.Configuration["AUTH_DB_CONNECTION"]))
{
    // The name only: a connection string holds a password and is never printed.
    Console.Error.WriteLine("error: AUTH_DB_CONNECTION is not set (an Npgsql connection string)");
    return 2;
}

// An unexpected error is a plain problem: no exception text, no stack, nothing that could carry a secret.
app.UseExceptionHandler(errors => errors.Run(async http =>
{
    http.Response.StatusCode = StatusCodes.Status500InternalServerError;
    await Problems.Internal(http).ExecuteAsync(http);
}));
if (!string.IsNullOrWhiteSpace(app.Configuration["AUTH_TRUSTED_PROXIES"])) app.UseForwardedHeaders();
app.UseRateLimiter();

app.MapGet("/healthz", () => Results.Ok());
app.MapRegister();

app.Run();
return 0;

// The integration tests start the real application through WebApplicationFactory<Program>.
public partial class Program;

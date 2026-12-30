using System.Threading.RateLimiting;
using Auth.Api.Domain;
using Auth.Api.Features.Accounts.GetMe;
using Auth.Api.Features.Accounts.Register;
using Auth.Api.Features.Admin.Users;
using Auth.Api.Features.Keys.GetPublicKeys;
using Auth.Api.Features.Stream.CreateTicket;
using Auth.Api.Features.Tokens.Login;
using Auth.Api.Features.Tokens.Logout;
using Auth.Api.Features.Tokens.Refresh;
using Auth.Api.Infrastructure;
using Auth.Api.Infrastructure.Persistence;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;

// `Auth.Api migrate` applies the database migrations, seeds the admin user and exits.
if (args.Length > 0 && args[0] == "migrate")
{
    return await MigrateCommand.RunAsync(Environment.GetEnvironmentVariable, Console.Out, Console.Error);
}

// `Auth.Api healthcheck` asks this container's own /healthz (the image's HEALTHCHECK); the exit code is the answer and nothing is printed.
if (args.Length > 0 && args[0] == "healthcheck")
{
    return await HealthCheckCommand.RunAsync(Environment.GetEnvironmentVariable);
}

// `Auth.Api genkey` prints a new RSA signing key (PKCS#8 PEM) to put in AUTH_JWT_PRIVATE_KEY_PEM. It is the only thing this program ever prints that is a secret.
if (args.Length > 0 && args[0] == "genkey")
{
    Console.Out.Write(JwtKeys.Generate());
    return 0;
}

var builder = WebApplication.CreateBuilder(args);

// AUTH_TRUSTED_PROXIES is read once and checked at start: a bad value stops the service (the message names the variable, never the value).
if (!TrustedProxies.TryParse(builder.Configuration["AUTH_TRUSTED_PROXIES"], out var trustedProxies, out var trustedProxiesError))
{
    Console.Error.WriteLine("error: " + trustedProxiesError);
    return 2;
}

// The connection string is read when the first request needs it, from AUTH_DB_CONNECTION (environment only, never logged).
builder.Services.AddDbContext<AuthDbContext>((sp, options) =>
    options.UseNpgsql(sp.GetRequiredService<IConfiguration>()["AUTH_DB_CONNECTION"]));

// POST /register: a fixed window per client address, AUTH_REGISTER_RATE_PER_MINUTE requests a minute (default 10).
builder.Services.AddRateLimiter(options =>
{
    options.OnRejected = async (context, ct) =>
    {
        var retry = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var after) ? after : TimeSpan.FromMinutes(1);
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        await Problems.TooManyRequestsAsync(context.HttpContext, retry);
    };
    // POST /login: a fixed window per client address (AUTH_LOGIN_RATE_PER_MINUTE, default 10). The per-email limit is EmailRateLimiter.
    options.AddPolicy("login", http =>
    {
        var limit = int.TryParse(http.RequestServices.GetRequiredService<IConfiguration>()["AUTH_LOGIN_RATE_PER_MINUTE"], out var n) && n > 0 ? n : 10;
        return RateLimitPartition.GetFixedWindowLimiter(
            ClientKey.For(http.Connection.RemoteIpAddress),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    });
    // GET /.well-known/jwks.json: a fixed window per client address (AUTH_JWKS_RATE_PER_MINUTE, default 60).
    options.AddPolicy("jwks", http =>
    {
        var limit = int.TryParse(http.RequestServices.GetRequiredService<IConfiguration>()["AUTH_JWKS_RATE_PER_MINUTE"], out var n) && n > 0 ? n : 60;
        return RateLimitPartition.GetFixedWindowLimiter(
            ClientKey.For(http.Connection.RemoteIpAddress),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    });
    // POST /refresh and POST /logout: a fixed window per client address (AUTH_REFRESH_RATE_PER_MINUTE and AUTH_LOGOUT_RATE_PER_MINUTE, default 30).
    foreach (var (policy, setting) in new[] { ("refresh", "AUTH_REFRESH_RATE_PER_MINUTE"), ("logout", "AUTH_LOGOUT_RATE_PER_MINUTE") })
    {
        options.AddPolicy(policy, http =>
        {
            var limit = int.TryParse(http.RequestServices.GetRequiredService<IConfiguration>()[setting], out var n) && n > 0 ? n : 30;
            return RateLimitPartition.GetFixedWindowLimiter(
                ClientKey.For(http.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
        });
    }
    options.AddPolicy("register", http =>
    {
        var limit = int.TryParse(http.RequestServices.GetRequiredService<IConfiguration>()["AUTH_REGISTER_RATE_PER_MINUTE"], out var n) && n > 0 ? n : 10;
        return RateLimitPartition.GetFixedWindowLimiter(
            ClientKey.For(http.Connection.RemoteIpAddress),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    });
});

// Tokens: the RSA key is loaded and checked when the first request needs it and, at start, below (a bad key stops the service).
builder.Services.AddSingleton(sp =>
    JwtKeys.TryLoad(sp.GetRequiredService<IConfiguration>()["AUTH_JWT_PRIVATE_KEY_PEM"], sp.GetRequiredService<IConfiguration>()["AUTH_JWT_PREVIOUS_PUBLIC_KEY_PEM"], out _)
    ?? throw new InvalidOperationException("the signing key is not usable"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<TokenIssuer>();
builder.Services.AddSingleton<TokenValidator>();
builder.Services.AddSingleton<TicketStore>();
builder.Services.AddHostedService<RefreshTokenPruner>();
builder.Services.AddSingleton(sp => new EmailRateLimiter(
    int.TryParse(sp.GetRequiredService<IConfiguration>()["AUTH_LOGIN_RATE_PER_EMAIL_PER_MINUTE"], out var n) && n > 0 ? n : 5,
    sp.GetRequiredService<TimeProvider>()));

// At most this many password hashes at once (each takes about 19 MiB), and a caller waits at most 5 seconds for a slot.
builder.Services.AddSingleton(sp => new HashGate(
    int.TryParse(sp.GetRequiredService<IConfiguration>()["AUTH_MAX_CONCURRENT_HASHES"], out var n) && n > 0 ? n : Math.Clamp(Environment.ProcessorCount, 1, 4),
    TimeSpan.FromSeconds(5)));

// The client address is the connection's, unless AUTH_TRUSTED_PROXIES lists the proxies (comma-separated IPs or networks, such as the gateway's) whose
// X-Forwarded-For is believed. With none listed the header is ignored, so nobody can pick their own rate-limit bucket.
builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor;
    options.ForwardLimit = 1;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    foreach (var address in trustedProxies!.Addresses) options.KnownProxies.Add(address);
    foreach (var network in trustedProxies.Networks) options.KnownIPNetworks.Add(network);
});

var app = builder.Build();

if (string.IsNullOrWhiteSpace(app.Configuration["AUTH_DB_CONNECTION"]))
{
    // The name only: a connection string holds a password and is never printed.
    Console.Error.WriteLine("error: AUTH_DB_CONNECTION is not set (an Npgsql connection string)");
    return 2;
}

// The signing key is checked at start: the name of the variable is printed, never a part of the key.
if (JwtKeys.TryLoad(app.Configuration["AUTH_JWT_PRIVATE_KEY_PEM"], app.Configuration["AUTH_JWT_PREVIOUS_PUBLIC_KEY_PEM"], out var keyError) is null)
{
    Console.Error.WriteLine("error: " + keyError);
    return 2;
}

// Stream tickets live in Valkey. Without its address the endpoint answers 500 (fail closed); the name of the variable is all that is printed.
if (!app.Services.GetRequiredService<TicketStore>().Configured)
{
    Console.Error.WriteLine("warning: AUTH_REDIS_ADDR is not set (host:port of Valkey): POST /stream-ticket will answer 500");
}

// An unexpected error is a plain problem: no exception text, no stack, nothing that could carry a secret.
app.UseExceptionHandler(errors => errors.Run(async http =>
{
    http.Response.StatusCode = StatusCodes.Status500InternalServerError;
    await Problems.Internal(http).ExecuteAsync(http);
}));
if (trustedProxies!.Addresses.Count + trustedProxies.Networks.Count > 0) app.UseForwardedHeaders(); // decided from the parsed list: with none, the header is never believed
app.UseRateLimiter();
app.UseDenyUnmarkedEndpoints();

app.MapGet("/healthz", () => Results.Ok()).AllowPublic();
app.MapRegister();
app.MapLogin();
app.MapRefresh();
app.MapLogout();
app.MapGetPublicKeys();
app.MapGetMe();
app.MapCreateTicket();
app.MapAdminUsers();

app.Run();
return 0;

// The integration tests start the real application through WebApplicationFactory<Program>.
public partial class Program;

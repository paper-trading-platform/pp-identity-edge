using Microsoft.AspNetCore.Cors.Infrastructure;

namespace Gateway.Api.Features.Cors;

/// <summary>
/// CORS for exactly one origin, the dashboard's (`Cors:DashboardOrigin`), compared as a whole string: no wildcard, no prefix or suffix match,
/// no reflection of whatever Origin arrives. Credentials are allowed because the refresh cookie travels with the dashboard's calls, which is
/// exactly why an origin list or `*` must never be used here. No setting means no origin is allowed.
/// </summary>
public static class DashboardCors
{
    private const string Policy = "dashboard";

    public static IServiceCollection AddDashboardCors(this IServiceCollection services, IConfiguration configuration)
    {
        var origin = configuration["Cors:DashboardOrigin"];
        if (!string.IsNullOrWhiteSpace(origin) && !IsValidOrigin(origin))
        {
            // the name of the setting only: the value is not echoed
            throw new InvalidOperationException("Cors:DashboardOrigin must be one http or https origin such as http://localhost:4200 (no path, query or wildcard)");
        }

        return services.AddCors(options => options.AddPolicy(Policy, policy =>
        {
            if (string.IsNullOrWhiteSpace(origin)) policy.SetIsOriginAllowed(_ => false);
            else policy.SetIsOriginAllowed(candidate => string.Equals(candidate, origin, StringComparison.Ordinal));
            policy
                .WithMethods("GET", "POST", "PUT", "DELETE", "OPTIONS")
                .WithHeaders("Authorization", "Content-Type", "Idempotency-Key", "X-Request-Id")
                .WithExposedHeaders("X-Request-Id", "Retry-After")
                .AllowCredentials()
                .SetPreflightMaxAge(TimeSpan.FromMinutes(10));
        }));
    }

    public static IApplicationBuilder UseDashboardCors(this IApplicationBuilder app) => app.UseCors(Policy);

    internal static bool IsValidOrigin(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https"
        && string.Equals(uri.GetLeftPart(UriPartial.Authority), value, StringComparison.Ordinal)
        && !value.Contains('*') && !value.Contains(',') && !value.Contains(' ');
}

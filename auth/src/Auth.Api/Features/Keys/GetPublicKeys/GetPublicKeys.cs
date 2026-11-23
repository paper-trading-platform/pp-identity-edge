using Auth.Api.Infrastructure;

namespace Auth.Api.Features.Keys.GetPublicKeys;

// GET /.well-known/jwks.json (contracts/openapi/auth.yaml, getJwks; docs/wp/E1.4.md). Public on purpose and outside /api: the gateway and
// the other services fetch it to verify access tokens locally. It carries only public members (kty, use, alg, kid, n, e) of the current
// key and, during a rotation, the previous one; nothing here can reach the private key.
public static class GetPublicKeys
{
    public static IEndpointRouteBuilder MapGetPublicKeys(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/.well-known/jwks.json", Handle).RequireRateLimiting("jwks").AllowPublic();
        return routes;
    }

    private static IResult Handle(HttpContext http, JwtKeys keys)
    {
        http.Response.Headers.CacheControl = "public, max-age=300";
        return Results.Json(new
        {
            keys = keys.Published.Select(k => new { kty = "RSA", use = "sig", alg = "RS256", kid = k.Kid, n = k.N, e = k.E }).ToArray(),
        });
    }
}

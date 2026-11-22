namespace Auth.Api.Infrastructure;

/// <summary>The `pp_refresh` cookie of the contract: HttpOnly, Secure, SameSite=Strict, scoped to /api/auth, seven days. Written by hand so the attributes are exactly the contract's.</summary>
public static class RefreshCookie
{
    public const string Name = "pp_refresh";
    public const string Path = "/api/auth";

    public static void Set(HttpResponse response, string value) =>
        response.Headers.Append("Set-Cookie", $"{Name}={value}; Max-Age=604800; Path={Path}; Secure; HttpOnly; SameSite=Strict");

    public static void Clear(HttpResponse response) =>
        response.Headers.Append("Set-Cookie", $"{Name}=; Max-Age=0; Path={Path}; Secure; HttpOnly; SameSite=Strict");
}

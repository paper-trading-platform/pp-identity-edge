using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using YamlDotNet.RepresentationModel;

namespace Gateway.Tests;

public sealed record Seen(string Method, string PathAndQuery, string? Authorization, string Body, string? RequestId = null, IReadOnlyDictionary<string, string>? HeaderMap = null)
{
    public IReadOnlyDictionary<string, string> Headers => HeaderMap ?? new Dictionary<string, string>();
}

/// <summary>A real HTTP server on a loopback port that records every request it gets and answers with its own name.</summary>
public sealed class FakeBackend : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ConcurrentQueue<Seen> _seen = new();

    private FakeBackend(string name, WebApplication app, string address)
    {
        Name = name;
        _app = app;
        Address = address;
    }

    public string Name { get; }

    public string Address { get; }

    /// <summary>Delays every answer (a hanging backend).</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>The status every answer has (a failing backend).</summary>
    public int Status { get; set; } = 200;

    public IReadOnlyList<Seen> Requests => [.. _seen];

    public static async Task<FakeBackend> StartAsync(string name)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        FakeBackend? self = null;
        app.Run(async http =>
        {
            using var reader = new StreamReader(http.Request.Body);
            var body = await reader.ReadToEndAsync();
            self!._seen.Enqueue(new Seen(http.Request.Method, http.Request.Path + http.Request.QueryString, http.Request.Headers.Authorization.ToString() is { Length: > 0 } a ? a : null, body, http.Request.Headers["X-Request-Id"].ToString() is { Length: > 0 } r ? r : null, http.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString())));
            if (self.Delay > TimeSpan.Zero) await Task.Delay(self.Delay, http.RequestAborted);
            http.Response.StatusCode = self.Status;
            http.Response.ContentType = "application/json";
            await http.Response.WriteAsync("{\"backend\":\"" + self.Name + "\"}");
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        self = new FakeBackend(name, app, address);
        return self;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>The real gateway with its four backends replaced by fake ones (or by an address nobody listens on) and a fake key-set server.</summary>
public sealed class GatewayEnv : IAsyncDisposable
{
    public static readonly string[] Clusters = ["auth", "market-data", "ledger", "ingestion"];

    private GatewayEnv(WebApplicationFactory<Program> factory, Dictionary<string, FakeBackend?> backends, FakeBackend? ingestionOps, FakeJwks jwks, TestKey key, string? defaultToken)
    {
        Factory = factory;
        Backends = backends;
        IngestionOps = ingestionOps;
        Jwks = jwks;
        Key = key;
        DefaultToken = defaultToken;
        Client = factory.CreateClient();
        if (defaultToken is not null) Client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + defaultToken);
    }

    public WebApplicationFactory<Program> Factory { get; }

    public Dictionary<string, FakeBackend?> Backends { get; }

    /// <summary>Ingestion's ops port (/healthz and /metrics, open), apart from its control API in <see cref="Backends"/> (E12.6).</summary>
    public FakeBackend? IngestionOps { get; }

    public FakeJwks Jwks { get; }

    /// <summary>The key auth "publishes" and signs the test tokens with.</summary>
    public TestKey Key { get; }

    /// <summary>A token with every permission, sent by <see cref="Client"/> and <see cref="RawAsync"/> unless the test asks for none.</summary>
    public string? DefaultToken { get; }

    /// <summary>The client sends <see cref="DefaultToken"/> (a user with both permissions) unless the environment was made without it.</summary>
    public HttpClient Client { get; }

    public static async Task<GatewayEnv> CreateAsync(IEnumerable<string>? absent = null, IDictionary<string, string?>? settings = null, bool withDefaultToken = true)
    {
        var missing = (absent ?? []).ToHashSet();
        var backends = new Dictionary<string, FakeBackend?>();
        foreach (var name in Clusters) backends[name] = missing.Contains(name) ? null : await FakeBackend.StartAsync(name);
        var ingestionOps = missing.Contains("ingestion") ? null : await FakeBackend.StartAsync("ingestion-ops");
        var key = new TestKey();
        var jwks = await FakeJwks.StartAsync(key);
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            foreach (var (name, backend) in backends)
            {
                b.UseSetting($"ReverseProxy:Clusters:{name}:Destinations:d1:Address", backend?.Address ?? "http://127.0.0.1:1");
            }
            b.UseSetting("ReverseProxy:Clusters:ingestion:Metadata:HealthAddress", ingestionOps?.Address ?? "http://127.0.0.1:1");
            b.UseSetting("Auth:JwksUrl", jwks.Url);
            b.UseSetting("Auth:JwksMinRefreshSeconds", "1");
            foreach (var (k, value) in settings ?? new Dictionary<string, string?>()) b.UseSetting(k, value);
        });
        var token = withDefaultToken ? Tokens.Create(key, ["orders:write", "replay:control", "users:manage", "instruments:manage"], ["trader", "admin"]) : null;
        return new GatewayEnv(factory, backends, ingestionOps, jwks, key, token);
    }

    public IEnumerable<Seen> Everything() => Backends.Values.Append(IngestionOps).Where(b => b is not null).SelectMany(b => b!.Requests);

    /// <summary>A new client that sends no Authorization header.</summary>
    public HttpClient Anonymous() => Factory.CreateClient();

    /// <summary>Sends a request whose path is exactly as given (no client-side normalisation of dot segments or escapes).</summary>
    public async Task<(int Status, string Body)> RawAsync(string method, string rawPath, string? token = null)
    {
        var context = await Factory.Server.SendAsync(c =>
        {
            c.Request.Method = method;
            c.Request.Path = new PathString(rawPath);
            var bearer = token ?? DefaultToken;
            if (bearer is not null) c.Request.Headers.Authorization = "Bearer " + bearer;
        });
        using var reader = new StreamReader(context.Response.Body);
        return (context.Response.StatusCode, await reader.ReadToEndAsync());
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Factory.DisposeAsync();
        foreach (var backend in Backends.Values.Append(IngestionOps)) if (backend is not null) await backend.DisposeAsync();
        await Jwks.DisposeAsync();
        Key.Dispose();
    }
}

/// <summary>Reads the OpenAPI files of the umbrella's contracts/ folder.</summary>
public static class Contracts
{
    public static string Find(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
            var umbrella = Path.Combine(dir.FullName, "..", relative); // the repo is cloned inside the umbrella
            if (File.Exists(umbrella)) return Path.GetFullPath(umbrella);
        }
        throw new FileNotFoundException("contract file not found: " + relative);
    }

    /// <summary>What the contract says an operation needs: `anonymous` (security: [] or the refresh cookie), `authenticated` or `perm:&lt;name&gt;`.</summary>
    public static IEnumerable<(string Method, string Path, string Access)> OperationsWithAccess(string file)
    {
        var yaml = new YamlStream();
        using (var reader = new StringReader(File.ReadAllText(Find("contracts/openapi/" + file)))) yaml.Load(reader);
        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        var prefix = ((YamlScalarNode)((YamlMappingNode)((YamlSequenceNode)root.Children["servers"]).Children[0]).Children["url"]).Value!.TrimEnd('/');
        var topLevel = root.Children.TryGetValue("security", out var top) ? Access((YamlSequenceNode)top) : "authenticated";
        foreach (var (key, value) in (YamlMappingNode)root.Children["paths"])
        {
            var item = (YamlMappingNode)value;
            if (item.Children.ContainsKey("servers")) continue;
            foreach (var (member, operation) in item.Children)
            {
                var name = ((YamlScalarNode)member).Value!;
                if (name is not ("get" or "post" or "put" or "delete" or "patch")) continue;
                var op = (YamlMappingNode)operation;
                var access = op.Children.TryGetValue("security", out var own) ? Access((YamlSequenceNode)own) : topLevel;
                yield return (name.ToUpperInvariant(), prefix + ((YamlScalarNode)key).Value, access);
            }
        }
    }

    private static string Access(YamlSequenceNode security)
    {
        if (security.Children.Count == 0) return "anonymous";
        var requirement = (YamlMappingNode)security.Children[0];
        if (requirement.Children.ContainsKey("refreshCookie")) return "anonymous"; // the cookie is checked by auth, not by the gateway
        var scopes = (YamlSequenceNode)requirement.Children["bearer"];
        return scopes.Children.Count == 0 ? "authenticated" : "perm:" + ((YamlScalarNode)scopes.Children[0]).Value;
    }

    /// <summary>Every (method, full path with the server prefix) of an OpenAPI file; a path with its own `servers` entry is left out.</summary>
    public static IEnumerable<(string Method, string Path)> Operations(string file)
    {
        var yaml = new YamlStream();
        using (var reader = new StringReader(File.ReadAllText(Find("contracts/openapi/" + file)))) yaml.Load(reader);
        var root = (YamlMappingNode)yaml.Documents[0].RootNode;
        var prefix = ((YamlScalarNode)((YamlMappingNode)((YamlSequenceNode)root.Children["servers"]).Children[0]).Children["url"]).Value!.TrimEnd('/');
        foreach (var (key, value) in (YamlMappingNode)root.Children["paths"])
        {
            var item = (YamlMappingNode)value;
            if (item.Children.ContainsKey("servers")) continue; // the key set is served at the root and is not routed
            foreach (var (member, _) in item.Children)
            {
                var name = ((YamlScalarNode)member).Value!;
                if (name is "get" or "post" or "put" or "delete" or "patch") yield return (name.ToUpperInvariant(), prefix + ((YamlScalarNode)key).Value);
            }
        }
    }
}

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

public sealed record Seen(string Method, string PathAndQuery, string? Authorization, string Body, string? RequestId = null);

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
            self!._seen.Enqueue(new Seen(http.Request.Method, http.Request.Path + http.Request.QueryString, http.Request.Headers.Authorization.ToString() is { Length: > 0 } a ? a : null, body, http.Request.Headers["X-Request-Id"].ToString() is { Length: > 0 } r ? r : null));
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

/// <summary>The real gateway with its four backends replaced by fake ones (or by an address nobody listens on).</summary>
public sealed class GatewayEnv : IAsyncDisposable
{
    public static readonly string[] Clusters = ["auth", "market-data", "ledger", "ingestion"];

    private GatewayEnv(WebApplicationFactory<Program> factory, Dictionary<string, FakeBackend?> backends)
    {
        Factory = factory;
        Backends = backends;
        Client = factory.CreateClient();
    }

    public WebApplicationFactory<Program> Factory { get; }

    public Dictionary<string, FakeBackend?> Backends { get; }

    public HttpClient Client { get; }

    public static async Task<GatewayEnv> CreateAsync(IEnumerable<string>? absent = null, IDictionary<string, string?>? settings = null)
    {
        var missing = (absent ?? []).ToHashSet();
        var backends = new Dictionary<string, FakeBackend?>();
        foreach (var name in Clusters) backends[name] = missing.Contains(name) ? null : await FakeBackend.StartAsync(name);
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            foreach (var (name, backend) in backends)
            {
                b.UseSetting($"ReverseProxy:Clusters:{name}:Destinations:d1:Address", backend?.Address ?? "http://127.0.0.1:1");
            }
            foreach (var (key, value) in settings ?? new Dictionary<string, string?>()) b.UseSetting(key, value);
        });
        return new GatewayEnv(factory, backends);
    }

    public IEnumerable<Seen> Everything() => Backends.Values.Where(b => b is not null).SelectMany(b => b!.Requests);

    /// <summary>Sends a request whose path is exactly as given (no client-side normalisation of dot segments or escapes).</summary>
    public async Task<(int Status, string Body)> RawAsync(string method, string rawPath)
    {
        var context = await Factory.Server.SendAsync(c =>
        {
            c.Request.Method = method;
            c.Request.Path = new PathString(rawPath);
        });
        using var reader = new StreamReader(context.Response.Body);
        return (context.Response.StatusCode, await reader.ReadToEndAsync());
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Factory.DisposeAsync();
        foreach (var backend in Backends.Values) if (backend is not null) await backend.DisposeAsync();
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

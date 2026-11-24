using System.Text.Json;
using System.Text.Json.Nodes;
using Auth.Api.Infrastructure.Persistence;
using Auth.Tests.Persistence;
using Json.Schema;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using YamlDotNet.RepresentationModel;

namespace Auth.Tests;

/// <summary>Every log line (message and exception text) the application wrote, so a test can prove a secret never reached one.</summary>
public sealed class CapturedLogs : ILoggerProvider
{
    private readonly List<string> _lines = [];

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (_lines) return [.. _lines];
        }
    }

    public ILogger CreateLogger(string categoryName) => new Capture(this);

    public void Dispose()
    {
    }

    private sealed class Capture(CapturedLogs owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, exception) + (exception is null ? "" : " " + exception);
            lock (owner._lines) owner._lines.Add(text);
        }
    }
}

/// <summary>The real application against a throwaway migrated PostgreSQL database.</summary>
public sealed class AuthEnv : IAsyncDisposable
{
    private readonly WebApplicationFactory<Program> _factory;

    private AuthEnv(WebApplicationFactory<Program> factory, string connectionString, CapturedLogs logs)
    {
        _factory = factory;
        ConnectionString = connectionString;
        Logs = logs;
        Client = factory.CreateClient();
    }

    public string ConnectionString { get; }

    public CapturedLogs Logs { get; }

    public HttpClient Client { get; }

    public IServiceProvider Services => _factory.Services;

    public static async Task<AuthEnv> CreateAsync(PostgresFixture pg, IDictionary<string, string?>? settings = null, Action<IWebHostBuilder>? configure = null)
    {
        var cs = await pg.NewDatabaseAsync();
        var options = new DbContextOptionsBuilder<AuthDbContext>().UseNpgsql(cs).Options;
        await using (var db = new AuthDbContext(options))
        {
            await db.Database.MigrateAsync();
        }
        var logs = new CapturedLogs();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AUTH_DB_CONNECTION", cs);
            b.UseSetting("AUTH_REGISTER_RATE_PER_MINUTE", "100000"); // tests that are not about the limit must never hit it
            b.UseSetting("AUTH_LOGIN_RATE_PER_MINUTE", "100000");
            b.UseSetting("AUTH_LOGIN_RATE_PER_EMAIL_PER_MINUTE", "100000");
            b.UseSetting("AUTH_JWT_PRIVATE_KEY_PEM", TestKeys.PrivatePem);
            foreach (var (key, value) in settings ?? new Dictionary<string, string?>()) b.UseSetting(key, value);
            b.ConfigureLogging(l => l.AddProvider(logs));
            configure?.Invoke(b);
        });
        return new AuthEnv(factory, cs, logs);
    }

    /// <summary>A POST whose whole response (status, headers, body) the test wants to look at.</summary>
    public async Task<HttpResponseMessage> PostRawAsync(string url, string json, IDictionary<string, string>? headers = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        foreach (var (k, v) in headers ?? new Dictionary<string, string>()) request.Headers.Add(k, v);
        return await Client.SendAsync(request);
    }

    public async Task<(int Status, JsonElement Body, string ContentType)> PostJsonAsync(string url, string json)
    {
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        using var response = await Client.PostAsync(url, content);
        var text = await response.Content.ReadAsStringAsync();
        var body = text.Length == 0 ? default : ParseOrDefault(text);
        return ((int)response.StatusCode, body, response.Content.Headers.ContentType?.MediaType ?? "");
    }

    private static JsonElement ParseOrDefault(string text)
    {
        try
        {
            return JsonDocument.Parse(text).RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    /// <summary>Every endpoint of the running application and whether it declared itself public on purpose or protected (deny by default).</summary>
    public IEnumerable<(string Pattern, bool Public, bool Protected)> Endpoints() =>
        _factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Select(e => (e.RoutePattern.RawText ?? "", e.Metadata.GetMetadata<Api.Infrastructure.PublicEndpoint>() is not null, e.Metadata.GetMetadata<Api.Infrastructure.ProtectedEndpoint>() is not null));

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _factory.DisposeAsync();
        Npgsql.NpgsqlConnection.ClearAllPools();
    }
}

/// <summary>Reads the OpenAPI schemas of the umbrella's contracts/ folder (the service reads them, never edits them).</summary>
public static class ContractFiles
{
    private static readonly Dictionary<string, JsonNode> Documents = [];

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

    private static JsonNode Load(string yamlPath)
    {
        if (!Documents.TryGetValue(yamlPath, out var doc))
        {
            var stream = new YamlStream();
            using (var reader = new StringReader(File.ReadAllText(yamlPath))) stream.Load(reader);
            doc = FromYaml(stream.Documents[0].RootNode)!;
            Documents[yamlPath] = doc;
        }
        return doc;
    }

    private static JsonNode? FromYaml(YamlNode node) => node switch
    {
        YamlMappingNode map => new JsonObject(map.Children.Select(c => KeyValuePair.Create(((YamlScalarNode)c.Key).Value!, FromYaml(c.Value)))),
        YamlSequenceNode seq => new JsonArray(seq.Children.Select(FromYaml).ToArray()),
        YamlScalarNode { Style: YamlDotNet.Core.ScalarStyle.Plain } sc => sc.Value switch
        {
            "true" => JsonValue.Create(true),
            "false" => JsonValue.Create(false),
            "null" or "~" or "" or null => null,
            var v when long.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) => JsonValue.Create(n),
            var v when double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) => JsonValue.Create(d),
            var v => JsonValue.Create(v),
        },
        YamlScalarNode sc => JsonValue.Create(sc.Value),
        _ => throw new InvalidOperationException("unsupported YAML node"),
    };

    /// <summary>The schema `#/components/schemas/{name}` of an OpenAPI file, with every $ref (also into common.yaml) inlined.</summary>
    public static JsonSchema Schema(string openApiRelative, string name)
    {
        var path = Find(openApiRelative);
        return JsonSchema.FromText(Resolve(Load(path)["components"]!["schemas"]![name]!, path).ToJsonString());
    }

    private static JsonNode Resolve(JsonNode node, string file)
    {
        switch (node)
        {
            case JsonObject obj when obj["$ref"] is JsonValue r:
                {
                    var split = r.GetValue<string>().Split('#');
                    var target = split[0] == "" ? file : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, split[0]));
                    JsonNode? at = Load(target);
                    foreach (var part in split[1].Trim('/').Split('/')) at = at![part];
                    return Resolve(at!, target);
                }
            case JsonObject obj:
                {
                    var copy = new JsonObject();
                    foreach (var (key, value) in obj)
                    {
                        if (key is "example" or "examples" or "writeOnly") continue; // documentation keywords, not validation
                        copy[key] = value is null ? null : Resolve(value, file);
                    }
                    return copy;
                }
            case JsonArray arr:
                {
                    var copy = new JsonArray();
                    foreach (var value in arr) copy.Add(value is null ? null : Resolve(value, file));
                    return copy;
                }
            default:
                return node.DeepClone();
        }
    }

    public static void AssertValid(JsonSchema schema, JsonElement body)
    {
        var result = schema.Evaluate(body, new EvaluationOptions { OutputFormat = OutputFormat.List });
        Assert.True(result.IsValid, JsonSerializer.Serialize(result));
    }
}

/// <summary>One RSA key pair for the whole test run (made at run time, never committed).</summary>
public static class TestKeys
{
    public static readonly System.Security.Cryptography.RSA Rsa = System.Security.Cryptography.RSA.Create(2048);

    public static string PrivatePem { get; } = Rsa.ExportPkcs8PrivateKeyPem();

    /// <summary>The public half, for verifying what the service signed.</summary>
    public static Microsoft.IdentityModel.Tokens.RsaSecurityKey PublicKey()
    {
        var pub = System.Security.Cryptography.RSA.Create();
        pub.ImportRSAPublicKey(Rsa.ExportRSAPublicKey(), out _);
        return new Microsoft.IdentityModel.Tokens.RsaSecurityKey(pub);
    }
}

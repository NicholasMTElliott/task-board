using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TaskBoard.RunTokens;

namespace TaskBoard.ToolGateway.Tests;

/// <summary>A scripted web reader: answers /search, /fetch and /healthz without any network.</summary>
internal sealed class FakeReader : HttpMessageHandler
{
    public List<(string Path, JsonNode? Body, string? Key)> Calls { get; } = [];
    public int InFlight, MaxInFlight;
    public TimeSpan Delay { get; set; } = TimeSpan.Zero;
    public Func<string, JsonNode, object> Fetch { get; set; } = (url, _) => url switch
    {
        "http://seed.example.com/" => new { finalUrl = url, status = 200, contentType = "text/html", text = "seed page", truncated = false, links = new[] { "http://linked.example.com/page" } },
        "http://redirect.example.com/old" => new { finalUrl = "http://redirect.example.com/new", status = 200, contentType = "text/html", text = "moved", truncated = false, links = Array.Empty<string>() },
        _ => new { finalUrl = url, status = 200, contentType = "text/plain", text = "page for " + url, truncated = false, links = Array.Empty<string>() },
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        JsonNode? body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct));
        lock (Calls) Calls.Add((path, body, request.Headers.TryGetValues("X-Reader-Key", out var k) ? k.Single() : null));
        var now = Interlocked.Increment(ref InFlight);
        int seen;
        while (now > (seen = MaxInFlight)) if (Interlocked.CompareExchange(ref MaxInFlight, now, seen) == seen) break;
        try
        {
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            object result = path switch
            {
                "/healthz" => new { ok = true },
                "/search" => new { results = new[] { new { url = "https://found.example.org/a", title = "A", snippet = "alpha" }, new { url = "https://found.example.org/b", title = "B", snippet = "beta" } } },
                "/fetch" => Fetch(body!["url"]!.GetValue<string>(), body),
                _ => new { error = "nope" },
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(result), Encoding.UTF8, "application/json") };
        }
        finally { Interlocked.Decrement(ref InFlight); }
    }
}

internal sealed class GatewayFactory : WebApplicationFactory<Program>
{
    public string Dir { get; }
    public string KeyText { get; }
    public byte[] Key { get; }
    public FakeReader Reader { get; } = new();
    public Dictionary<string, string?> Extra { get; } = [];
    public string LogDir => Path.Combine(Dir, "logs");

    /// <summary>Leave the folder behind on dispose (a test that simulates a restart reuses it).</summary>
    public bool KeepDir { get; set; }

    /// <summary>Keep the gateway's own HTTP handler instead of the fake reader (the container's service graph).</summary>
    public bool RealHandler { get; set; }

    public GatewayFactory(string? dir = null, string? keyText = null)
    {
        Dir = dir ?? Directory.CreateTempSubdirectory("aiboard-toolgw-test-").FullName;
        Directory.CreateDirectory(LogDir);
        KeyText = keyText ?? RunTokenKeyFile.Generate();
        Key = Base64Url.DecodeFromChars(KeyText);
        File.WriteAllText(Path.Combine(Dir, "tools.key"), KeyText);
        if (!File.Exists(Path.Combine(Dir, "reader.key"))) File.WriteAllText(Path.Combine(Dir, "reader.key"), RunTokenKeyFile.Generate());
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, c) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["ToolGateway:KeyFile"] = Path.Combine(Dir, "tools.key"),
                ["ToolGateway:ReaderKeyFile"] = Path.Combine(Dir, "reader.key"),
                ["ToolGateway:LogDir"] = LogDir,
            };
            foreach (var (k, v) in Extra) settings[k] = v;
            c.AddInMemoryCollection(settings);
        });
        builder.ConfigureServices(s => { if (!RealHandler) s.AddSingleton<HttpMessageHandler>(Reader); });
    }

    public string Seed(string container, params string[] urls)
    {
        var store = new ToolStore(LogDir);
        return store.WriteSeeds(container, urls);
    }

    public string Token(string run = "run1", string container = "aiboard-run-1", string[]? tools = null, int search = 5, int fetch = 5,
        string? seedsSha = null, DateTimeOffset? exp = null, long card = 7) =>
        ToolToken.Issue(Key, new ToolClaims(run, container, card, "proj", exp ?? DateTimeOffset.UtcNow.AddHours(1),
            tools ?? ["echo", "web_search", "web_fetch"], search, fetch, seedsSha ?? ToolToken.SeedsHash([])));

    public HttpClient Client(string? token)
    {
        var c = CreateClient();
        if (token is not null) c.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return c;
    }

    public static async Task<JsonNode> Rpc(HttpClient c, string method, object? ps = null, int id = 1)
    {
        var response = await c.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id, method, @params = ps });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    public static async Task<(bool IsError, string Text)> Call(HttpClient c, string tool, object args)
    {
        var r = await Rpc(c, "tools/call", new { name = tool, arguments = args });
        var result = r["result"]!;
        return (result["isError"]!.GetValue<bool>(), result["content"]![0]!["text"]!.GetValue<string>());
    }

    /// <summary>The outcome lines of a container's log (intent lines, written before a call reaches the reader, are left out).</summary>
    public List<JsonNode> LogLines(string container) =>
        RawLogLines(container).Where(l => l["verdict"]!.GetValue<string>() != "intent").ToList();

    public List<JsonNode> RawLogLines(string container)
    {
        var path = Path.Combine(LogDir, container + ".jsonl");
        return File.Exists(path) ? File.ReadAllLines(path).Select(l => JsonNode.Parse(l)!).ToList() : [];
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!KeepDir) try { Directory.Delete(Dir, true); } catch (IOException) { }
    }
}

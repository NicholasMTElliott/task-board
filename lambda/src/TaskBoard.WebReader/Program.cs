using System.Buffers.Text;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using TaskBoard.RunTokens;
using TaskBoard.WebReader;

var builder = WebApplication.CreateBuilder(args);

var settings = builder.Configuration.GetSection("WebReader").Get<ReaderOptions>() ?? new ReaderOptions();
settings.Validate(builder.Environment.EnvironmentName);

builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.Limits.MaxRequestBodySize = 16 * 1024;
    k.ConfigureEndpointDefaults(o => o.Protocols = HttpProtocols.Http1);
    if (!string.IsNullOrWhiteSpace(settings.ListenSubnet))
    {
        // Only the tools network interface (all routes) and loopback (/healthz only). Never the reader-egress side.
        var subnet = Cidr.Parse(settings.ListenSubnet);
        var own = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(u => u.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && subnet.Contains(a))
            ?? throw new InvalidOperationException("WebReader: no interface address lies inside WebReader:ListenSubnet.");
        k.Listen(own, settings.Port);
        k.Listen(IPAddress.Loopback, settings.Port);
    }
});

builder.Services.AddOptions<ReaderOptions>().Bind(builder.Configuration.GetSection("WebReader"));
builder.Services.AddSingleton(sp =>
{
    var o = sp.GetRequiredService<IOptions<ReaderOptions>>().Value;
    var blocked = SafeConnect.OwnSubnets().ToList();
    var allowed = o.TestAllowCidrs.Select(Cidr.Parse).ToList();
    return new AddressFilter(blocked, allowed);
});
// Tests register their own resolver and connector after these (the last registration wins).
builder.Services.AddSingleton<HostResolver>(SafeConnect.SystemResolver);
builder.Services.AddSingleton<ConnectFunc>(SafeConnect.SystemConnector);
builder.Services.AddSingleton<SafeConnect>();
builder.Services.AddSingleton<PageFetcher>();
builder.Services.AddSingleton(sp => new SearchClient(
    sp.GetRequiredService<IOptions<ReaderOptions>>(),
    new HttpClient(sp.GetService<HttpMessageHandler>() ?? new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false })
    { Timeout = Timeout.InfiniteTimeSpan }));
builder.Services.AddSingleton(sp => new SemaphoreSlim(sp.GetRequiredService<IOptions<ReaderOptions>>().Value.MaxConcurrent));

var app = builder.Build();

string? keyProblem = null;
string keyText = "";
try
{
    var path = app.Services.GetRequiredService<IOptions<ReaderOptions>>().Value.KeyFile;
    keyText = Base64Url.EncodeToString(RunTokenKeyFile.Read(path));
}
catch (OwnerFileException ex) { keyProblem = ex.Message; }
if (keyProblem is not null) app.Logger.LogError("Web reader is not ready: {Problem}", keyProblem);
var keyBytes = Encoding.ASCII.GetBytes(keyText);
var runPattern = new Regex(@"\A[A-Za-z0-9._-]{1,128}\z", RegexOptions.Compiled);

static async Task WriteJson(HttpContext c, int status, object body)
{
    c.Response.StatusCode = status;
    c.Response.ContentType = "application/json";
    await c.Response.WriteAsync(JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
}

static async Task<JsonDocument?> ReadBody(HttpContext c)
{
    try { return await JsonDocument.ParseAsync(c.Request.Body, cancellationToken: c.RequestAborted); }
    catch (JsonException) { return null; }
}

var search = app.Services.GetRequiredService<SearchClient>();
var fetcher = app.Services.GetRequiredService<PageFetcher>();
var gate = app.Services.GetRequiredService<SemaphoreSlim>();

app.Run(async context =>
{
    var path = context.Request.Path.Value ?? "";
    var method = context.Request.Method;
    var loopback = context.Connection.LocalIpAddress is { } local && IPAddress.IsLoopback(local);

    // Loopback answers /healthz only (the container's own healthcheck); every other request needs the shared key.
    if (loopback && !(path == "/healthz" && HttpMethods.IsGet(method)))
    {
        await WriteJson(context, 404, new { error = "not found" });
        return;
    }
    if (!loopback)
    {
        var presented = Encoding.ASCII.GetBytes(context.Request.Headers["X-Reader-Key"].ToString());
        if (keyProblem is not null || presented.Length != keyBytes.Length || !CryptographicOperations.FixedTimeEquals(presented, keyBytes))
        {
            await WriteJson(context, 401, new { error = "unauthorized" });
            return;
        }
    }

    if (path == "/healthz" && HttpMethods.IsGet(method))
    {
        if (keyProblem is not null) { await WriteJson(context, 503, new { error = "no usable key file" }); return; }
        if (await search.HealthyAsync(context.RequestAborted)) await WriteJson(context, 200, new { ok = true });
        else await WriteJson(context, 503, new { error = "search backend is not healthy" });
        return;
    }

    if (path == "/search" && HttpMethods.IsPost(method))
    {
        using var doc = await ReadBody(context);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) { await WriteJson(context, 400, new { error = "bad request" }); return; }
        var query = doc.RootElement.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString() ?? "" : "";
        var count = doc.RootElement.TryGetProperty("count", out var n) && n.TryGetInt32(out var parsed) ? parsed : 5;
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(5), context.RequestAborted)) { await WriteJson(context, 200, new { error = "reader is busy" }); return; }
        try
        {
            var result = await search.SearchAsync(query, count, context.RequestAborted);
            await WriteJson(context, 200, result.Ok ? new { results = result.Results!.Select(h => new { url = h.Url, title = h.Title, snippet = h.Snippet }) } : new { error = result.Error });
        }
        finally { gate.Release(); }
        return;
    }

    if (path == "/fetch" && HttpMethods.IsPost(method))
    {
        using var doc = await ReadBody(context);
        if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) { await WriteJson(context, 400, new { error = "bad request" }); return; }
        var root = doc.RootElement;
        var url = root.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() ?? "" : "";
        var run = root.TryGetProperty("run", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
        var maxChars = root.TryGetProperty("maxChars", out var m) && m.TryGetInt32(out var mc) ? mc : 20000;
        if (!runPattern.IsMatch(run) || maxChars < 1 || maxChars > 40000) { await WriteJson(context, 400, new { error = "bad request" }); return; }
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(5), context.RequestAborted)) { await WriteJson(context, 200, new { error = "reader is busy" }); return; }
        try
        {
            var result = await fetcher.FetchAsync(run, url, maxChars, context.RequestAborted);
            await WriteJson(context, 200, result.Ok
                ? new { finalUrl = result.FinalUrl, status = result.Status, contentType = result.ContentType, text = result.Text, links = result.Links, truncated = result.Truncated }
                : (object)new { error = result.Error });
        }
        finally { gate.Release(); }
        return;
    }

    await WriteJson(context, 404, new { error = "not found" });
});

app.Run();

public partial class Program;

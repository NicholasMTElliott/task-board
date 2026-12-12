using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace TaskBoard.ToolGateway;

public sealed record ReaderSearchHit(string Url, string Title, string Snippet);
public sealed record ReaderSearch(string? Error, IReadOnlyList<ReaderSearchHit> Hits);
public sealed record ReaderPage(string? Error, string FinalUrl, int Status, string ContentType, string Text, IReadOnlyList<string> Links, bool Truncated);

/// <summary>Talks to the web reader on the tools network. A refusal or an outage is an error value, never an exception.</summary>
public sealed class ReaderClient(IOptions<GatewayOptions> options, HttpClient http, Credentials credentials)
{
    private const int MaxResponseBytes = 1024 * 1024;

    private async Task<(JsonDocument? Doc, string? Error)> PostAsync(string path, object body, CancellationToken ct)
    {
        if (credentials.ReaderKey is null) return (null, "web reader key is missing");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(options.Value.ReaderTimeoutSeconds));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, options.Value.ReaderUrl.TrimEnd('/') + path)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            };
            request.Headers.TryAddWithoutValidation("X-Reader-Key", credentials.ReaderKey);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!response.IsSuccessStatusCode) return (null, $"reader answered {(int)response.StatusCode}");
            await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
            var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int n;
            while ((n = await stream.ReadAsync(chunk, cts.Token)) > 0)
            {
                buffer.Write(chunk, 0, n);
                if (buffer.Length > MaxResponseBytes) return (null, "reader answer is too large");
            }
            buffer.Position = 0;
            return (await JsonDocument.ParseAsync(buffer, cancellationToken: cts.Token), null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (null, "reader timed out"); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException) { return (null, "reader is unavailable"); }
    }

    public async Task<ReaderSearch> SearchAsync(string query, int count, CancellationToken ct)
    {
        var (doc, error) = await PostAsync("/search", new { query, count }, ct);
        using var _ = doc;
        if (doc is null) return new ReaderSearch(error, []);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String) return new ReaderSearch(e.GetString(), []);
        var hits = new List<ReaderSearchHit>();
        if (root.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
            foreach (var r in results.EnumerateArray())
                hits.Add(new ReaderSearchHit(Str(r, "url"), Str(r, "title"), Str(r, "snippet")));
        return new ReaderSearch(null, hits);
    }

    public async Task<ReaderPage> FetchAsync(string run, string url, int maxChars, CancellationToken ct)
    {
        var (doc, error) = await PostAsync("/fetch", new { url, run, maxChars }, ct);
        using var _ = doc;
        if (doc is null) return new ReaderPage(error, "", 0, "", "", [], false);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String)
            return new ReaderPage(e.GetString(), "", 0, "", "", [], false);
        var links = new List<string>();
        if (root.TryGetProperty("links", out var l) && l.ValueKind == JsonValueKind.Array)
            foreach (var x in l.EnumerateArray()) if (x.ValueKind == JsonValueKind.String) links.Add(x.GetString()!);
        return new ReaderPage(null, Str(root, "finalUrl"), root.TryGetProperty("status", out var s) && s.TryGetInt32(out var st) ? st : 0,
            Str(root, "contentType"), Str(root, "text"), links, root.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True);
    }

    public async Task<bool> HealthyAsync(CancellationToken ct)
    {
        if (credentials.ReaderKey is null) return false;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, options.Value.ReaderUrl.TrimEnd('/') + "/healthz");
            request.Headers.TryAddWithoutValidation("X-Reader-Key", credentials.ReaderKey);
            using var response = await http.SendAsync(request, cts.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { return false; }
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}

/// <summary>The two keys the gateway holds. Read once at start.</summary>
public sealed class Credentials
{
    public Credentials(IOptions<GatewayOptions> options, ILogger<Credentials> logger)
    {
        var o = options.Value;
        var problems = new List<string>();
        try { Key = TaskBoard.RunTokens.RunTokenKeyFile.Read(o.KeyFile); }
        catch (TaskBoard.RunTokens.OwnerFileException ex) { problems.Add("tools key file: " + ex.Message); }
        try
        {
            var bytes = TaskBoard.RunTokens.RunTokenKeyFile.Read(o.ReaderKeyFile);
            ReaderKey = Base64Url.EncodeToString(bytes);
        }
        catch (TaskBoard.RunTokens.OwnerFileException ex) { problems.Add("web reader key file: " + ex.Message); }
        Problem = problems.Count == 0 ? null : string.Join("; ", problems);
        if (Problem is not null) logger.LogError("Tool gateway is not ready: {Problem}", Problem);
    }

    public byte[]? Key { get; }
    public string? ReaderKey { get; }
    public string? Problem { get; }
    public bool Ready => Key is not null && ReaderKey is not null;
}

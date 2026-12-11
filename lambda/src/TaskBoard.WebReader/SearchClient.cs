using System.Text.Json;
using Microsoft.Extensions.Options;
using TaskBoard.RunTokens;

namespace TaskBoard.WebReader;

public sealed record SearchHit(string Url, string Title, string Snippet);

public sealed record SearchResult(string? Error, IReadOnlyList<SearchHit>? Results = null)
{
    public bool Ok => Error is null;
}

/// <summary>Asks the SearXNG service on the tools network. Results are data: URLs are canonical http(s) or dropped.</summary>
public sealed class SearchClient(IOptions<ReaderOptions> options, HttpClient http)
{
    public const int MaxQueryChars = 512;
    public const int MaxSnippetChars = 500;
    public const int MaxTitleChars = 200;
    private const int MaxResponseBytes = 2 * 1024 * 1024;

    public async Task<SearchResult> SearchAsync(string query, int count, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > MaxQueryChars) return new SearchResult("query is empty or too long");
        count = Math.Clamp(count, 1, 10);
        var url = $"{options.Value.SearxngUrl.TrimEnd('/')}/search?format=json&q={Uri.EscapeDataString(query)}";
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("X-Real-IP", "127.0.0.1");
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!response.IsSuccessStatusCode) return new SearchResult($"search backend answered {(int)response.StatusCode}");
            var body = await BodyReader.ReadAsync(response.Content, MaxResponseBytes, cts.Token);
            using var doc = JsonDocument.Parse(body);
            var hits = new List<SearchHit>();
            if (doc.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in results.EnumerateArray())
                {
                    if (hits.Count >= count) break;
                    var raw = r.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                    if (UrlCanonical.Canonical(raw) is not { } canonical) continue;
                    hits.Add(new SearchHit(canonical, Cut(Text(r, "title"), MaxTitleChars), Cut(Text(r, "content"), MaxSnippetChars)));
                }
            }
            return new SearchResult(null, hits);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new SearchResult("search timed out"); }
        catch (ReaderException ex) { return new SearchResult(ex.Message); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException) { return new SearchResult("search backend is unavailable"); }
    }

    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? HtmlText.StripControl(v.GetString() ?? "") : "";

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];

    public async Task<bool> HealthyAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var response = await http.GetAsync($"{options.Value.SearxngUrl.TrimEnd('/')}/healthz", cts.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { return false; }
    }
}

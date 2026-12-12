using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;
using TaskBoard.RunTokens;

namespace TaskBoard.WebReader;

/// <summary>What a fetch returns. Errors are values: <see cref="Error"/> set means nothing else is meaningful.</summary>
public sealed record FetchResult(
    string? Error, string? FinalUrl = null, int Status = 0, string? ContentType = null,
    string? Text = null, IReadOnlyList<string>? Links = null, bool Truncated = false)
{
    public bool Ok => Error is null;
    public static FetchResult Fail(string error) => new(error);
}

internal sealed record RawPage(string FinalUrl, int Status, string ContentType, string? Charset, byte[] Body);

/// <summary>
/// One page fetch: GET only, every hop re-parsed and re-checked, redirects followed by hand, robots.txt honoured,
/// size and time capped. The only code that talks to the open internet.
/// </summary>
public sealed class PageFetcher(IOptions<ReaderOptions> options, SafeConnect connect)
{
    public const string UserAgent = "aiboard-research/1";
    private static readonly string[] TextTypes = ["text/html", "text/plain", "text/markdown", "application/json"];

    private readonly ReaderOptions _o = options.Value;
    private readonly ConcurrentDictionary<string, Robots> _robots = new();

    public async Task<FetchResult> FetchAsync(string run, string url, int maxChars, CancellationToken ct)
    {
        using var total = CancellationTokenSource.CreateLinkedTokenSource(ct);
        total.CancelAfter(TimeSpan.FromSeconds(_o.TotalSeconds));
        using var handler = connect.CreateHandler(TimeSpan.FromSeconds(_o.ConnectSeconds));
        using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            var page = await GetAsync(client, run, url, _o.MaxBodyBytes, checkRobots: true, total.Token);
            if (page.Status is < 200 or > 299) return FetchResult.Fail($"http {page.Status}");
            if (!TextTypes.Contains(page.ContentType)) return FetchResult.Fail("unsupported type");

            var raw = BodyReader.Decode(page.Body, page.Charset);
            string text;
            IReadOnlyList<string> links = [];
            if (page.ContentType == "text/html")
            {
                var converted = HtmlText.Convert(raw, page.FinalUrl, _o.HtmlMaxDepth, _o.HtmlCpuMilliseconds);
                text = converted.Text;
                links = converted.Links;
            }
            else text = HtmlText.StripControl(raw);

            var truncated = text.Length > maxChars;
            if (truncated) text = text[..maxChars];
            return new FetchResult(null, page.FinalUrl, page.Status, page.ContentType, text, links, truncated);
        }
        catch (ReaderException ex) { return FetchResult.Fail(ex.Message); }
        catch (Exception ex) when (Unwrap(ex) is { } inner) { return FetchResult.Fail(inner.Message); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return FetchResult.Fail("timed out"); }
        catch (HttpRequestException) { return FetchResult.Fail("request failed"); }
        catch (IOException) { return FetchResult.Fail("request failed"); }
    }

    private static ReaderException? Unwrap(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is ReaderException r) return r;
        return null;
    }

    private async Task<RawPage> GetAsync(HttpClient client, string run, string startUrl, int cap, bool checkRobots, CancellationToken total)
    {
        var current = startUrl;
        for (var hop = 0; ; hop++)
        {
            if (HostRules.Refuse(current, out var uri) is { } refused) throw new ReaderException(refused);
            if (checkRobots && !await RobotsAllowAsync(client, run, uri, total))
                throw new ReaderException("blocked by robots.txt");

            using var hopCts = CancellationTokenSource.CreateLinkedTokenSource(total);
            hopCts.CancelAfter(TimeSpan.FromSeconds(_o.FetchSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "text/html,text/plain,text/markdown,application/json;q=0.9,*/*;q=0.1");
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, hopCts.Token);

            var status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                if (hop >= _o.MaxRedirects) throw new ReaderException("too many redirects");
                var location = response.Headers.Location;
                if (location is null) throw new ReaderException("redirect without a location");
                // A backslash or control character in the header is refused before resolving: URI parsers disagree about it.
                var text = location.OriginalString;
                var next = text.Any(c => c == '\\' || char.IsControl(c)) ? null
                    : Uri.TryCreate(uri, text, out var resolved) ? UrlCanonical.Canonical(resolved.AbsoluteUri) : null;
                current = next ?? throw new ReaderException("redirect to an unsupported address");
                continue;
            }

            var type = BodyReader.MediaType(response.Content.Headers.ContentType);
            var charset = response.Content.Headers.ContentType?.CharSet;
            // A robots.txt read (checkRobots false) accepts any type; a page must be one of the text types.
            if (checkRobots && status is >= 200 and <= 299 && !TextTypes.Contains(type)) throw new ReaderException("unsupported type");
            if (status is < 200 or > 299) return new RawPage(current, status, type, charset, []);

            var body = await BodyReader.ReadAsync(response.Content, cap, hopCts.Token);
            return new RawPage(current, status, type, charset, body);
        }
    }

    private async Task<bool> RobotsAllowAsync(HttpClient client, string run, Uri uri, CancellationToken total)
    {
        var origin = $"{uri.Scheme}://{uri.IdnHost}" + (uri.IsDefaultPort ? "" : ":" + uri.Port);
        var key = run + "|" + origin;
        if (!_robots.TryGetValue(key, out var rules))
        {
            try
            {
                var page = await GetAsync(client, run, origin + "/robots.txt", _o.RobotsMaxBytes, checkRobots: false, total);
                rules = page.Status is >= 200 and <= 299 ? Robots.Parse(BodyReader.Decode(page.Body, page.Charset)) : Robots.AllowAll;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !total.IsCancellationRequested)
            {
                rules = Robots.AllowAll; // a failed robots read means allowed
            }
            if (_robots.Count > 2000) _robots.Clear();
            _robots[key] = rules;
        }
        return rules.Allows(uri.PathAndQuery);
    }
}

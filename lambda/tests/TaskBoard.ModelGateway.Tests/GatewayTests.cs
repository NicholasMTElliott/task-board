using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TaskBoard.RunTokens;

namespace TaskBoard.ModelGateway.Tests;

public class GatewayTests
{
    /// <summary>A body shaped like the Claude CLI's (spikes/p3-b/results.md).</summary>
    private const string GoodBody = """
        {"model":"claude-opus-4-6","max_tokens":64000,"stream":true,
         "system":[{"type":"text","text":"you are an agent","cache_control":{"type":"ephemeral"}}],
         "messages":[{"role":"user","content":[{"type":"text","text":"hi"}]},
                     {"role":"assistant","content":[{"type":"thinking","thinking":"x","signature":"s"},{"type":"tool_use","id":"t1","name":"Read","input":{}}]},
                     {"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":[{"type":"text","text":"file"}]}]}],
         "tools":[{"name":"Read","description":"d","input_schema":{"type":"object"}},{"type":"custom","name":"Out","description":"d","input_schema":{"type":"object"},"cache_control":{"type":"ephemeral"}}],
         "metadata":{"user_id":"{\"device\":\"x\"}"},"thinking":{"type":"adaptive"},
         "context_management":{"edits":[{"type":"clear_thinking_20251015","keep":"all"}]},
         "output_config":{"effort":"max"}}
        """;

    private static HttpRequestMessage Post(string body, string? token, Action<HttpRequestMessage>? tweak = null, string path = "/v1/messages?beta=true")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        request.Headers.TryAddWithoutValidation("anthropic-beta", "claude-code-20250219,oauth-2025-04-20,interleaved-thinking-2025-05-14");
        request.Headers.TryAddWithoutValidation("x-app", "cli");
        request.Headers.TryAddWithoutValidation("x-stainless-os", "Linux");
        request.Headers.TryAddWithoutValidation("user-agent", "claude-cli/2.1.126 (external, sdk-cli)");
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        tweak?.Invoke(request);
        return request;
    }

    private static async Task<(HttpStatusCode Status, string Body, HttpResponseMessage Response)> Send(GatewayFactory f, HttpRequestMessage request)
    {
        var client = f.CreateClient();
        var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    private static string ErrorType(string body) =>
        JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("type").GetString()!;

    // ---- forwarding ----

    [Fact]
    public async Task Forwards_WithTheRealToken_AndOnlyAllowlistedHeaders()
    {
        using var f = new GatewayFactory();
        var run = f.Token();
        var (status, _, _) = await Send(f, Post(GoodBody, run, r =>
        {
            r.Headers.TryAddWithoutValidation("Cookie", "session=1");
            r.Headers.TryAddWithoutValidation("X-Forwarded-For", "10.0.0.1");
            r.Headers.TryAddWithoutValidation("x-evil", "1");
        }));

        Assert.Equal(HttpStatusCode.OK, status);
        var seen = Assert.Single(f.Seen);
        Assert.Equal("/v1/messages", seen.Path);
        Assert.Equal("?beta=true", seen.Query);
        Assert.Equal(["Bearer " + GatewayFactory.RealToken], seen.Headers["Authorization"]);
        Assert.DoesNotContain(run, string.Join(' ', seen.Headers.SelectMany(h => h.Value)));
        Assert.Equal("2023-06-01", Assert.Single(seen.Headers["anthropic-version"]));
        Assert.Equal("Linux", Assert.Single(seen.Headers["x-stainless-os"]));
        Assert.Contains("cli", seen.Headers["x-app"]);
        Assert.Contains("oauth-2025-04-20", Assert.Single(seen.Headers["anthropic-beta"]));
        foreach (var banned in new[] { "Cookie", "X-Forwarded-For", "x-evil", "x-api-key" })
            Assert.False(seen.Headers.ContainsKey(banned), banned);
        Assert.Equal(Encoding.UTF8.GetBytes(GoodBody), seen.Body);
    }

    [Fact]
    public async Task AlwaysSendsTheOauthBeta_EvenWhenTheAgentOmitsIt()
    {
        using var f = new GatewayFactory();
        await Send(f, Post(GoodBody, f.Token(), r =>
        {
            r.Headers.Remove("anthropic-beta");
        }));
        Assert.Equal("oauth-2025-04-20", Assert.Single(Assert.Single(f.Seen).Headers["anthropic-beta"]));
    }

    [Fact]
    public async Task Query_MayBeEmpty()
    {
        using var f = new GatewayFactory();
        var (status, _, _) = await Send(f, Post(GoodBody, f.Token(), path: "/v1/messages"));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("", Assert.Single(f.Seen).Query);
    }

    [Fact]
    public async Task Sse_BodyArrivesInChunks_BeforeUpstreamCompletes()
    {
        using var f = new GatewayFactory();
        var release = new TaskCompletionSource();
        f.Upstream = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new GatedStream("event: a\n\n"u8.ToArray(), "event: b\n\n"u8.ToArray(), release.Task))
            {
                Headers = { ContentType = new MediaTypeHeaderValue("text/event-stream") },
            },
        });

        var client = f.CreateClient();
        using var response = await client.SendAsync(Post(GoodBody, f.Token()), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
        await using var stream = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[64];
        var first = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("event: a\n\n", Encoding.UTF8.GetString(buffer, 0, first));

        Assert.False(release.Task.IsCompleted); // upstream is still open
        release.SetResult();
        var second = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("event: b\n\n", Encoding.UTF8.GetString(buffer, 0, second));
    }

    [Fact]
    public async Task RateLimit_PassesThroughUnchanged()
    {
        using var f = new GatewayFactory();
        f.Upstream = (_, _) =>
        {
            var r = new HttpResponseMessage((HttpStatusCode)429)
            {
                Content = new StringContent("""{"type":"error","error":{"type":"rate_limit_error","message":"slow"}}""", Encoding.UTF8, "application/json"),
            };
            r.Headers.TryAddWithoutValidation("retry-after", "30");
            r.Headers.TryAddWithoutValidation("request-id", "req_123");
            r.Headers.TryAddWithoutValidation("anthropic-ratelimit-requests-remaining", "0");
            r.Headers.TryAddWithoutValidation("set-cookie", "a=b");
            return Task.FromResult(r);
        };
        var (status, body, response) = await Send(f, Post(GoodBody, f.Token()));
        Assert.Equal((HttpStatusCode)429, status);
        Assert.Contains("rate_limit_error", body);
        Assert.Equal("30", response.Headers.GetValues("retry-after").Single());
        Assert.Equal("req_123", response.Headers.GetValues("request-id").Single());
        Assert.Equal("0", response.Headers.GetValues("anthropic-ratelimit-requests-remaining").Single());
        Assert.False(response.Headers.Contains("set-cookie"));
    }

    [Fact]
    public async Task UpstreamDown_Is502_InGatewayShape()
    {
        using var f = new GatewayFactory();
        f.Upstream = (_, _) => throw new HttpRequestException("boom");
        var (status, body, response) = await Send(f, Post(GoodBody, f.Token()));
        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Equal("aiboard_gateway", ErrorType(body));
        Assert.Equal("false", response.Headers.GetValues("x-should-retry").Single());
    }

    // ---- routes ----

    [Theory]
    [InlineData("GET", "/v1/messages")]
    [InlineData("PUT", "/v1/messages")]
    [InlineData("POST", "/v1/messages/batches")]
    [InlineData("POST", "/v1/messages/count_tokens")]
    [InlineData("POST", "/v1/models")]
    [InlineData("POST", "/v1/messages/../models")]
    [InlineData("POST", "/")]
    [InlineData("POST", "/V1/Messages")]
    [InlineData("GET", "/v1/models")]
    public async Task OtherRoutes_Are404(string method, string path)
    {
        using var f = new GatewayFactory();
        var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = new StringContent(GoodBody, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", f.Token());
        var (status, body, _) = await Send(f, request);
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Equal("aiboard_gateway", ErrorType(body));
        Assert.Empty(f.Seen);
    }

    [Fact]
    public async Task DoubleSlashPath_Is404()
    {
        using var f = new GatewayFactory();
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri("http://localhost//v1/messages")) { Content = new StringContent(GoodBody, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", f.Token());
        var (status, _, _) = await Send(f, request);
        Assert.Equal(HttpStatusCode.NotFound, status);
        Assert.Empty(f.Seen);
    }

    [Fact]
    public async Task Healthz_Is200_WithSecrets_And503_Without()
    {
        using (var ok = new GatewayFactory())
            Assert.Equal(HttpStatusCode.OK, (await ok.CreateClient().GetAsync("/healthz")).StatusCode);
        using var bad = new GatewayFactory(writeToken: false);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await bad.CreateClient().GetAsync("/healthz")).StatusCode);
    }

    [Fact]
    public async Task MissingClaudeToken_Is503_AndNothingIsForwarded()
    {
        using var f = new GatewayFactory(writeToken: false);
        var (status, body, _) = await Send(f, Post(GoodBody, f.Token()));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("aiboard_gateway", ErrorType(body));
        Assert.Empty(f.Seen);
    }

    [Fact]
    public async Task ReplacingTheTokenFile_NeedsARestart()
    {
        using var f = new GatewayFactory();
        await Send(f, Post(GoodBody, f.Token()));
        f.WriteToken("another-token-0123456789abcdef");
        await Send(f, Post(GoodBody, f.Token()));
        Assert.All(f.Seen, s => Assert.Equal(["Bearer " + GatewayFactory.RealToken], s.Headers["Authorization"]));
    }

    // ---- authentication ----

    public static TheoryData<string> BadAuth() => new() { "missing", "garbage", "expired", "other-key", "tools-audience", "codex-provider", "x-api-key", "two-headers", "basic" };

    [Theory]
    [MemberData(nameof(BadAuth))]
    public async Task BadAuthentication_Is401_AndNothingIsForwarded(string kind)
    {
        using var f = new GatewayFactory();
        var good = f.Token();
        var request = kind switch
        {
            "missing" => Post(GoodBody, null),
            "garbage" => Post(GoodBody, "not-a-token"),
            "expired" => Post(GoodBody, f.Token(seconds: -5)),
            "other-key" => Post(GoodBody, f.Token(key: new byte[32])),
            "tools-audience" => Post(GoodBody, f.Token(aud: RunClaims.ToolsAudience)),
            "codex-provider" => Post(GoodBody, f.Token(provider: "codex")),
            "x-api-key" => Post(GoodBody, good, r => r.Headers.TryAddWithoutValidation("x-api-key", "sk-ant-anything")),
            "two-headers" => Post(GoodBody, null, r => r.Headers.TryAddWithoutValidation("Authorization", [$"Bearer {good}", $"Bearer {good}"])),
            "basic" => Post(GoodBody, null, r => r.Headers.Authorization = new AuthenticationHeaderValue("Basic", good)),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var (status, body, response) = await Send(f, request);
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("aiboard_gateway", ErrorType(body));
        Assert.Equal("false", response.Headers.GetValues("x-should-retry").Single());
        Assert.DoesNotContain(good, body);
        Assert.Empty(f.Seen);
    }

    // ---- body and header rules ----

    public static TheoryData<string, string> RefusedBodies() => new()
    {
        { "server tool", GoodBody.Replace("\"tools\":[", "\"tools\":[{\"type\":\"web_search_20250305\",\"name\":\"web_search\"},") },
        { "mcp_servers", GoodBody.Replace("\"max_tokens\"", "\"mcp_servers\":[{\"type\":\"url\",\"url\":\"https://x\",\"name\":\"x\"}],\"max_tokens\"") },
        { "container", GoodBody.Replace("\"max_tokens\"", "\"container\":\"c\",\"max_tokens\"") },
        { "service_tier", GoodBody.Replace("\"max_tokens\"", "\"service_tier\":\"auto\",\"max_tokens\"") },
        { "duplicate tools key", GoodBody.Replace("\"tools\":[", "\"tools\":[],\"tools\":[") },
        { "duplicate nested key", GoodBody.Replace("{\"user_id\":", "{\"user_id\":\"a\",\"user_id\":") },
        { "metadata extra key", GoodBody.Replace("\"metadata\":{", "\"metadata\":{\"other\":1,") },
        { "output_config extra key", GoodBody.Replace("\"effort\":\"max\"", "\"effort\":\"max\",\"format\":{}") },
        { "tool extra key", GoodBody.Replace("\"name\":\"Read\",", "\"name\":\"Read\",\"url\":\"https://x\",") },
        { "context edit type", GoodBody.Replace("clear_thinking_20251015", "clear_tool_uses_20250919") },
        { "image url source", GoodBody.Replace("{\"type\":\"text\",\"text\":\"hi\"}", "{\"type\":\"image\",\"source\":{\"type\":\"url\",\"url\":\"https://x/i.png\"}}") },
        { "image file source", GoodBody.Replace("{\"type\":\"text\",\"text\":\"hi\"}", "{\"type\":\"image\",\"source\":{\"type\":\"file\",\"file_id\":\"f\"}}") },
        { "document url source", GoodBody.Replace("{\"type\":\"text\",\"text\":\"hi\"}", "{\"type\":\"document\",\"source\":{\"type\":\"url\",\"url\":\"https://x/d.pdf\"}}") },
        { "server_tool_use block", GoodBody.Replace("{\"type\":\"text\",\"text\":\"hi\"}", "{\"type\":\"server_tool_use\",\"id\":\"s\",\"name\":\"web_search\",\"input\":{}}") },
        { "nested search result", GoodBody.Replace("{\"type\":\"text\",\"text\":\"file\"}", "{\"type\":\"search_result\",\"source\":\"s\",\"title\":\"t\",\"content\":[]}") },
        { "unknown block", GoodBody.Replace("{\"type\":\"text\",\"text\":\"hi\"}", "{\"type\":\"container_upload\",\"file_id\":\"f\"}") },
        { "message extra key", GoodBody.Replace("{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"hi\"", "{\"role\":\"user\",\"x\":1,\"content\":[{\"type\":\"text\",\"text\":\"hi\"") },
        { "not an object", "[1,2]" },
    };

    [Theory]
    [MemberData(nameof(RefusedBodies))]
    public async Task RefusedBody_Is403_BeforeAnyUpstreamCall(string name, string body)
    {
        using var f = new GatewayFactory();
        var (status, text, response) = await Send(f, Post(body, f.Token()));
        Assert.True(status == HttpStatusCode.Forbidden, $"{name}: {status} {text}");
        Assert.Equal("aiboard_gateway", ErrorType(text));
        Assert.Equal("false", response.Headers.GetValues("x-should-retry").Single());
        Assert.Empty(f.Seen);
    }

    [Theory]
    [InlineData("mcp-client-2025-04-04")]
    [InlineData("code-execution-2025-05-22")]
    [InlineData("web-search-2025-03-05")]
    [InlineData("files-api-2025-04-14")]
    [InlineData("skills-2025-10-02")]
    [InlineData("computer-use-2025-01-24")]
    [InlineData("something-new-2030-01-01")]
    public async Task UnknownBeta_Is403_EvenWhenMixedWithAllowedOnes(string beta)
    {
        using var f = new GatewayFactory();
        var (status, text, _) = await Send(f, Post(GoodBody, f.Token(), r =>
        {
            r.Headers.Remove("anthropic-beta");
            r.Headers.TryAddWithoutValidation("anthropic-beta", ["oauth-2025-04-20", $"claude-code-20250219, {beta}"]);
        }));
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("anthropic-beta", text);
        Assert.Empty(f.Seen);
    }

    [Fact]
    public async Task EveryBetaTheCliSends_Passes()
    {
        using var f = new GatewayFactory();
        var all = string.Join(",", RequestPolicy.BetaValues);
        var (status, _, _) = await Send(f, Post(GoodBody, f.Token(), r =>
        {
            r.Headers.Remove("anthropic-beta");
            r.Headers.TryAddWithoutValidation("anthropic-beta", all);
        }));
        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Theory]
    [InlineData("{\"model\":\"m\"} trailing")]
    [InlineData("{\"model\":")]
    [InlineData("")]
    public async Task MalformedJson_Is400(string body)
    {
        using var f = new GatewayFactory();
        var (status, _, _) = await Send(f, Post(body, f.Token()));
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(f.Seen);
    }

    [Fact]
    public async Task DeeplyNestedJson_IsRefused()
    {
        using var f = new GatewayFactory();
        var deep = "{\"metadata\":" + new string('[', 100) + new string(']', 100) + "}";
        var (status, _, _) = await Send(f, Post(deep, f.Token()));
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Empty(f.Seen);
    }

    [Fact]
    public async Task ContentEncoding_Is415()
    {
        using var f = new GatewayFactory();
        var (status, _, _) = await Send(f, Post(GoodBody, f.Token(), r => r.Content!.Headers.ContentEncoding.Add("gzip")));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, status);
        Assert.Empty(f.Seen);
    }

    [Fact]
    public async Task WrongContentType_Is415()
    {
        using var f = new GatewayFactory();
        var (status, _, _) = await Send(f, Post(GoodBody, f.Token(), r => r.Content = new StringContent(GoodBody, Encoding.UTF8, "text/plain")));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, status);
        Assert.Empty(f.Seen);
    }

    [Theory]
    [InlineData("/v1/messages?beta=true&x=1")]
    [InlineData("/v1/messages?beta=false")]
    [InlineData("/v1/messages?foo=bar")]
    public async Task OtherQueries_AreRefused(string path)
    {
        using var f = new GatewayFactory();
        var (status, _, _) = await Send(f, Post(GoodBody, f.Token(), path: path));
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Empty(f.Seen);
    }

    [Fact]
    public async Task OversizeBody_Is413()
    {
        using var f = new GatewayFactory(settings: new() { ["ModelGateway:MaxBodyBytes"] = "2048" });
        var big = "{\"model\":\"" + new string('a', 5000) + "\"}";
        var (status, _, _) = await Send(f, Post(big, f.Token()));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, status);
        Assert.Empty(f.Seen);
    }

    [Fact]
    public async Task BodyExactlyAtTheLimit_Passes()
    {
        var core = "{\"model\":\"" + new string('a', 2048 - 12) + "\"}";
        Assert.Equal(2048, core.Length);
        using var f = new GatewayFactory(settings: new() { ["ModelGateway:MaxBodyBytes"] = "2048" });
        var (status, _, _) = await Send(f, Post(core, f.Token()));
        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Fact]
    public async Task ConcurrencyCap_Is429_BeyondTheLimit()
    {
        using var f = new GatewayFactory(settings: new() { ["ModelGateway:MaxConcurrent"] = "1" });
        var gate = new TaskCompletionSource();
        f.Upstream = async (_, _) =>
        {
            await gate.Task;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        };
        var first = Send(f, Post(GoodBody, f.Token()));
        while (true) { lock (f.Seen) { if (f.Seen.Count > 0) break; } await Task.Delay(10); }

        var (status, body, response) = await Send(f, Post(GoodBody, f.Token()));
        Assert.Equal((HttpStatusCode)429, status);
        Assert.Equal("aiboard_gateway", ErrorType(body));
        // The one gateway answer worth retrying: the worker's retry-later handling, and the CLI's own, see "retry".
        Assert.Equal("true", response.Headers.GetValues("x-should-retry").Single());
        Assert.Equal("5", response.Headers.GetValues("retry-after").Single());

        gate.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await first).Status);
    }

    [Fact]
    public async Task PerRunCap_OneRunCannotHoldTheGateway_AnotherRunStillPasses()
    {
        using var f = new GatewayFactory(settings: new() { ["ModelGateway:MaxPerRun"] = "1" });
        var gate = new TaskCompletionSource();
        f.Upstream = async (_, _) =>
        {
            await gate.Task;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        };
        var first = Send(f, Post(GoodBody, f.Token(run: "run-a")));
        while (true) { lock (f.Seen) { if (f.Seen.Count > 0) break; } await Task.Delay(10); }

        var (status, _, response) = await Send(f, Post(GoodBody, f.Token(run: "run-a")));
        Assert.Equal((HttpStatusCode)429, status);
        Assert.Equal("5", response.Headers.GetValues("retry-after").Single());

        var other = Send(f, Post(GoodBody, f.Token(run: "run-b")));
        while (true) { lock (f.Seen) { if (f.Seen.Count > 1) break; } await Task.Delay(10); }
        gate.SetResult();
        Assert.Equal(HttpStatusCode.OK, (await first).Status);
        Assert.Equal(HttpStatusCode.OK, (await other).Status);

        // The count came back down: run-a may send again.
        f.Upstream = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
        Assert.Equal(HttpStatusCode.OK, (await Send(f, Post(GoodBody, f.Token(run: "run-a")))).Status);
    }

    [Fact]
    public async Task ARefusedBody_NeverTakesAForwardingSlot()
    {
        // One slot, held by a request that waits upstream; bad bodies are still answered as bad bodies (403), not 429.
        using var f = new GatewayFactory(settings: new() { ["ModelGateway:MaxConcurrent"] = "1" });
        var gate = new TaskCompletionSource();
        f.Upstream = async (_, _) =>
        {
            await gate.Task;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        };
        var first = Send(f, Post(GoodBody, f.Token()));
        while (true) { lock (f.Seen) { if (f.Seen.Count > 0) break; } await Task.Delay(10); }

        var (status, _, _) = await Send(f, Post("{\"mcp_servers\":[]}", f.Token()));
        Assert.Equal(HttpStatusCode.Forbidden, status);

        gate.SetResult();
        await first;
    }

    [Fact]
    public async Task SlowBody_Is408_GatewayShaped()
    {
        using var f = new GatewayFactory(settings: new() { ["ModelGateway:BodyReadSeconds"] = "1" });
        // A sender that never finishes its body (the test filter swaps the request body for a stream that stalls until cancelled).
        var (status, body, response) = await Send(f, Post(GoodBody, f.Token(), r => r.Headers.TryAddWithoutValidation("x-test-body-fault", "stall")));

        Assert.Equal(HttpStatusCode.RequestTimeout, status);
        Assert.Equal("aiboard_gateway", ErrorType(body));
        Assert.Equal("false", response.Headers.GetValues("x-should-retry").Single());
        Assert.Empty(f.Seen);
    }

    [Fact]
    public async Task ChunkedBodyOverTheLimit_Is413()
    {
        using var f = new GatewayFactory(settings: new() { ["ModelGateway:MaxBodyBytes"] = "2048" });
        var big = new MemoryStream(Encoding.UTF8.GetBytes("{\"model\":\"" + new string('a', 5000) + "\"}"));
        var request = Post("", f.Token());
        request.Content = new StreamContent(new NonSeekable(big));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.TransferEncodingChunked = true;

        var (status, _, _) = await Send(f, request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, status);
        Assert.Empty(f.Seen);
    }

    [Fact]
    public async Task KestrelBodyLimitOnAChunkedBody_Is413_NotAnUpstreamFailure()
    {
        using var f = new GatewayFactory();
        var (status, body, _) = await Send(f, Post(GoodBody, f.Token(), r => r.Headers.TryAddWithoutValidation("x-test-body-fault", "413")));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, status);
        Assert.Equal("aiboard_gateway", ErrorType(body));
        Assert.Contains("\"verdict\":\"refused-body\"", f.Log.ToString());
        Assert.DoesNotContain("upstream-error", f.Log.ToString());
        Assert.Empty(f.Seen);
    }

    [Theory]
    [InlineData("{\"\\ud800\":1}")]
    [InlineData("{\"model\":\"\\ud800\"}")]
    [InlineData("{\"messages\":[{\"role\":\"user\",\"content\":\"\\udc00\"}],\"metadata\":{\"\\ud83d\":1}}")]
    public async Task LoneSurrogates_AreABadBody_400_NotAGatewayFailure(string body)
    {
        using var f = new GatewayFactory();
        var (status, text, response) = await Send(f, Post(body, f.Token()));

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("aiboard_gateway", ErrorType(text));
        Assert.Equal("false", response.Headers.GetValues("x-should-retry").Single());
        Assert.Contains("\"verdict\":\"refused-body\"", f.Log.ToString());
        Assert.DoesNotContain("\"verdict\":\"forwarded\"", f.Log.ToString());
        Assert.Empty(f.Seen);
    }

    [Fact]
    public async Task AnUnforeseenFailure_Is500_GatewayShaped_AndNeverLoggedAsForwarded()
    {
        using var f = new GatewayFactory();
        f.Upstream = (_, _) => throw new InvalidOperationException("surprise");

        var (status, body, _) = await Send(f, Post(GoodBody, f.Token()));

        Assert.Equal(HttpStatusCode.InternalServerError, status);
        Assert.Equal("aiboard_gateway", ErrorType(body));
        Assert.DoesNotContain("\"verdict\":\"forwarded\"", f.Log.ToString());
        Assert.Contains("\"verdict\":\"error\"", f.Log.ToString());
    }

    [Fact]
    public async Task UpstreamFailure_IsLoggedAsAnUpstreamError_NotForwarded()
    {
        using var f = new GatewayFactory();
        f.Upstream = (_, _) => throw new HttpRequestException("boom");

        await Send(f, Post(GoodBody, f.Token()));

        Assert.DoesNotContain("\"verdict\":\"forwarded\"", f.Log.ToString());
        Assert.Contains("\"verdict\":\"upstream-error\"", f.Log.ToString());
    }

    [Fact]
    public void Defaults_AreTheReviewedLimits()
    {
        var o = new GatewayOptions();
        Assert.Equal(16 * 1024 * 1024, o.MaxBodyBytes);
        Assert.Equal(8, o.MaxConcurrent);
        Assert.Equal(3, o.MaxPerRun);
        Assert.Equal(2, o.MaxValidating);
        Assert.Equal(60, o.BodyReadSeconds);
    }

    private sealed class NonSeekable(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, Math.Min(count, 512));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ---- log ----

    [Fact]
    public async Task Log_NamesTheRun_AndNeverHoldsATokenOrTheKey()
    {
        using var f = new GatewayFactory();
        var run = f.Token();
        await Send(f, Post(GoodBody, run));
        await Send(f, Post(GoodBody, "not-a-token"));
        await Send(f, Post(GoodBody.Replace("\"max_tokens\"", "\"mcp_servers\":[],\"max_tokens\""), run));
        var log = f.Log.ToString();

        Assert.Contains("\"run\":\"aiboard-run-demo-7-abcd1234\"", log);
        Assert.Contains("\"card\":7", log);
        Assert.Contains("\"verdict\":\"forwarded\"", log);
        Assert.Contains("\"verdict\":\"refused-auth\"", log);
        Assert.Contains("\"verdict\":\"refused-body\"", log);
        Assert.Contains("\"model\":\"claude-opus-4-6\"", log);
        Assert.DoesNotContain(GatewayFactory.RealToken, log);
        Assert.DoesNotContain(run, log);
        Assert.DoesNotContain(System.Buffers.Text.Base64Url.EncodeToString(f.Key), log);
        Assert.DoesNotContain("you are an agent", log); // never bodies
    }

    // ---- options ----

    [Fact]
    public void Upstream_OtherThanAnthropic_IsRefusedOutsideDevelopment()
    {
        var custom = new GatewayOptions { AnthropicUpstream = "http://fake-anthropic:8080" };
        Assert.Throws<InvalidOperationException>(() => custom.Validate("Production"));
        custom.Validate("Development");
        new GatewayOptions().Validate("Production");
        Assert.Throws<InvalidOperationException>(() => new GatewayOptions { AnthropicUpstream = "ftp://x" }.Validate("Development"));
        Assert.Throws<InvalidOperationException>(() => new GatewayOptions { AnthropicUpstream = "https://api.anthropic.com.evil.test" }.Validate("Production"));
    }
}

public class GatewayLogTests
{
    [Fact]
    public void ALineHoldingASecret_IsReplaced()
    {
        var output = new StringWriter();
        var log = new GatewayLog(output, () => ["super-secret-value-123"], TimeProvider.System);
        log.Write(new LogEntry("refused-body", "field super-secret-value-123 is not allowed", 403, "POST", "/v1/messages", "r", 1, "p", "m", 1, 1, 1));
        Assert.DoesNotContain("super-secret-value-123", output.ToString());
        Assert.Contains("log-suppressed", output.ToString());
    }

    [Fact]
    public void AgentControlledStrings_AreCutAndStrippedOfControlCharacters()
    {
        var output = new StringWriter();
        var log = new GatewayLog(output, () => [], TimeProvider.System);
        log.Write(new LogEntry("refused-body", null, 403, "POST", "/v1/messages", null, null, null, "bad\nmodel" + new string('x', 200), 0, 0, 0));
        var line = output.ToString();
        Assert.Single(line.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        using var doc = JsonDocument.Parse(line);
        var model = doc.RootElement.GetProperty("model").GetString()!;
        Assert.Equal(GatewayLog.MaxFieldChars, model.Length);
        Assert.DoesNotContain('\n', model);
    }
}

/// <summary>Yields one chunk, waits for the gate, yields a second chunk, ends.</summary>
internal sealed class GatedStream(byte[] first, byte[] second, Task gate) : Stream
{
    private int _stage;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        switch (_stage++)
        {
            case 0: first.CopyTo(buffer); return first.Length;
            case 1: await gate.WaitAsync(cancellationToken); second.CopyTo(buffer); return second.Length;
            default: return 0;
        }
    }
}

using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using TaskBoard.RunTokens;

namespace TaskBoard.ToolGateway.Tests;

public class GatewayTests
{
    // ---- MCP handshake (as in spikes/p3-3) ----

    [Fact]
    public async Task Handshake_initialize_initialized_list_ping()
    {
        using var f = new GatewayFactory();
        using var c = f.Client(f.Token());

        var init = await GatewayFactory.Rpc(c, "initialize", new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "x", version = "1" } });
        Assert.Equal("2025-11-25", init["result"]!["protocolVersion"]!.GetValue<string>());
        Assert.NotNull(init["result"]!["capabilities"]!["tools"]);
        Assert.Equal(1, init["id"]!.GetValue<int>());

        var note = await c.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", method = "notifications/initialized" });
        Assert.Equal(HttpStatusCode.Accepted, note.StatusCode);
        Assert.Equal("", await note.Content.ReadAsStringAsync());

        var list = await GatewayFactory.Rpc(c, "tools/list");
        Assert.Equal(["echo", "web_search", "web_fetch"], list["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()));
        Assert.Equal("object", list["result"]!["tools"]![0]!["inputSchema"]!["type"]!.GetValue<string>());

        Assert.NotNull((await GatewayFactory.Rpc(c, "ping"))["result"]);
    }

    [Fact]
    public async Task An_unknown_protocol_version_gets_the_newest_one_we_support()
    {
        using var f = new GatewayFactory();
        using var c = f.Client(f.Token());
        var init = await GatewayFactory.Rpc(c, "initialize", new { protocolVersion = "1999-01-01" });
        Assert.Equal("2025-11-25", init["result"]!["protocolVersion"]!.GetValue<string>());
        var older = await GatewayFactory.Rpc(c, "initialize", new { protocolVersion = "2025-03-26" });
        Assert.Equal("2025-03-26", older["result"]!["protocolVersion"]!.GetValue<string>());
    }

    [Fact]
    public async Task GET_and_DELETE_on_mcp_are_405()
    {
        using var f = new GatewayFactory();
        using var c = f.Client(f.Token());
        var get = await c.GetAsync("/mcp");
        Assert.Equal(HttpStatusCode.MethodNotAllowed, get.StatusCode);
        Assert.Equal("POST", get.Content.Headers.Allow.Single());
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await c.DeleteAsync("/mcp")).StatusCode);
    }

    [Fact]
    public async Task Protocol_faults_are_JSON_RPC_errors()
    {
        using var f = new GatewayFactory();
        using var c = f.Client(f.Token());
        var batch = await c.PostAsync("/mcp", new StringContent("[{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\"}]", Encoding.UTF8, "application/json"));
        Assert.Equal(-32600, JsonNode.Parse(await batch.Content.ReadAsStringAsync())!["error"]!["code"]!.GetValue<int>());
        var bad = await c.PostAsync("/mcp", new StringContent("{nope", Encoding.UTF8, "application/json"));
        Assert.Equal(-32700, JsonNode.Parse(await bad.Content.ReadAsStringAsync())!["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32601, (await GatewayFactory.Rpc(c, "resources/list"))["error"]!["code"]!.GetValue<int>());
    }

    // ---- tokens ----

    [Fact]
    public async Task Tools_list_returns_only_the_claimed_tools()
    {
        using var f = new GatewayFactory();
        using var c = f.Client(f.Token(tools: ["echo"]));
        var list = await GatewayFactory.Rpc(c, "tools/list");
        Assert.Equal(["echo"], list["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_tool_outside_the_claims_is_denied_and_logged()
    {
        using var f = new GatewayFactory();
        using var c = f.Client(f.Token(tools: ["echo"]));
        var (isError, text) = await GatewayFactory.Call(c, "web_fetch", new { url = "http://seed.example.com/" });
        Assert.True(isError);
        Assert.Contains("not allowed", text);
        var line = f.LogLines("aiboard-run-1").Single();
        Assert.Equal("denied", line["verdict"]!.GetValue<string>());
        Assert.Equal("not allowed", line["reason"]!.GetValue<string>());
        Assert.Empty(f.Reader.Calls);
    }

    [Fact]
    public async Task A_tool_the_gateway_does_not_have_is_denied_even_when_claimed()
    {
        using var f = new GatewayFactory();
        using var c = f.Client(f.Token(tools: ["tripo_generate"]));
        Assert.Empty((await GatewayFactory.Rpc(c, "tools/list"))["result"]!["tools"]!.AsArray());
        Assert.True((await GatewayFactory.Call(c, "tripo_generate", new { })).IsError);
    }

    [Fact]
    public async Task Missing_expired_foreign_and_wrong_audience_tokens_are_401()
    {
        using var f = new GatewayFactory();
        using var anonymous = f.Client(null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "ping" })).StatusCode);

        foreach (var token in new[]
        {
            f.Token(exp: DateTimeOffset.UtcNow.AddSeconds(-5)),
            ToolToken.Issue(RandomNumberGenerator.GetBytes(32), new ToolClaims("run1", "aiboard-run-1", 7, "proj", DateTimeOffset.UtcNow.AddHours(1), ["echo"], 1, 1, ToolToken.SeedsHash([]))),
            // A model-gateway token, even signed with the same key, is not a tool token.
            RunToken.Issue(f.Key, new RunClaims(RunClaims.ModelAudience, "run1", 7, "proj", "docker-claude-cli", DateTimeOffset.UtcNow.AddHours(1))),
            f.Token() + "x",
            "garbage",
        })
        {
            using var c = f.Client(token);
            var response = await c.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" });
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.DoesNotContain("tools", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task A_tool_token_is_useless_at_the_model_gateway_verifier()
    {
        using var f = new GatewayFactory();
        var verdict = RunToken.Verify(f.Key, f.Token(), RunClaims.ModelAudience, DateTimeOffset.UtcNow);
        Assert.False(verdict.Ok);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_seed_list_that_does_not_match_the_token_is_refused()
    {
        using var f = new GatewayFactory();
        f.Seed("aiboard-run-1", "http://seed.example.com/");
        using var wrong = f.Client(f.Token()); // token says: no seeds
        Assert.Equal(HttpStatusCode.Unauthorized, (await wrong.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "ping" })).StatusCode);
    }

    [Fact]
    public void A_token_with_the_most_claims_fits_one_env_file_line_and_default_header_limits()
    {
        using var f = new GatewayFactory();
        var token = ToolToken.Issue(f.Key, new ToolClaims(new string('r', 128), new string('c', 128), long.MaxValue, new string('p', 63),
            DateTimeOffset.UtcNow.AddHours(1), ["echo", "web_search", "web_fetch", "a", "b", "c", "d", "e"], 50, 50, ToolToken.SeedsHash(Enumerable.Range(0, 20).Select(i => $"http://e{i}.example.com/"))));
        Assert.True(("AIBOARD_TOOL_TOKEN=" + token).Length < 2000, token.Length.ToString());
        Assert.True(("Authorization: Bearer " + token).Length < 32 * 1024);
        Assert.True(ToolToken.Verify(f.Key, token, DateTimeOffset.UtcNow).Ok);
    }

    // ---- echo and the log ----

    [Fact]
    public async Task Echo_works_and_the_log_line_has_the_documented_shape()
    {
        using var f = new GatewayFactory();
        using var c = f.Client(f.Token());
        var (isError, text) = await GatewayFactory.Call(c, "echo", new { text = "hello" });
        Assert.False(isError);
        Assert.Equal("hello", text);
        var line = f.LogLines("aiboard-run-1").Single();
        Assert.True(Guid.TryParse(line["callId"]!.GetValue<string>(), out _));
        Assert.Equal("run1", line["run"]!.GetValue<string>());
        Assert.Equal("aiboard-run-1", line["container"]!.GetValue<string>());
        Assert.Equal(7, line["card"]!.GetValue<int>());
        Assert.Equal("proj", line["project"]!.GetValue<string>());
        Assert.Equal("echo", line["tool"]!.GetValue<string>());
        Assert.Equal("hello", line["args"]!.GetValue<string>());
        Assert.Equal("allowed", line["verdict"]!.GetValue<string>());
        Assert.NotNull(line["t"]);
    }

    [Fact]
    public async Task The_service_graph_resolves_without_test_doubles()
    {
        using var f = new GatewayFactory { RealHandler = true };
        using var c = f.Client(f.Token());
        Assert.Equal("hi", (await GatewayFactory.Call(c, "echo", new { text = "hi" })).Text);
    }

    [Fact]
    public async Task Echo_text_over_1000_characters_is_denied()
    {
        using var f = new GatewayFactory();
        using var c = f.Client(f.Token());
        Assert.True((await GatewayFactory.Call(c, "echo", new { text = new string('a', 1001) })).IsError);
    }

    // ---- provenance ----

    [Fact]
    public async Task A_seed_url_may_be_fetched_and_its_text_is_kept_by_sha()
    {
        using var f = new GatewayFactory();
        var sha = f.Seed("aiboard-run-1", "http://seed.example.com/");
        using var c = f.Client(f.Token(seedsSha: sha));
        var (isError, text) = await GatewayFactory.Call(c, "web_fetch", new { url = "HTTP://SEED.example.com:80/#top" });
        Assert.False(isError, text);
        var page = JsonNode.Parse(text)!;
        Assert.Equal("seed page", page["text"]!.GetValue<string>());
        var line = f.LogLines("aiboard-run-1").Single();
        Assert.Equal("http://seed.example.com/", line["args"]!.GetValue<string>());
        var textSha = line["textSha"]!.GetValue<string>();
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("seed page"))), textSha);
        Assert.True(File.Exists(Path.Combine(f.LogDir, "aiboard-run-1.d", textSha + ".txt")));
        Assert.Equal(("/fetch", "http://seed.example.com/"), (f.Reader.Calls.Single().Path, f.Reader.Calls.Single().Body!["url"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_search_result_and_then_a_link_of_a_fetched_page_are_allowed_but_an_invented_url_is_not()
    {
        using var f = new GatewayFactory();
        var sha = f.Seed("aiboard-run-1", "http://seed.example.com/");
        using var c = f.Client(f.Token(seedsSha: sha, search: 3, fetch: 10));

        var invented = await GatewayFactory.Call(c, "web_fetch", new { url = "http://invented.example.com/secret" });
        Assert.True(invented.IsError);
        Assert.Contains("not given in the task", invented.Text);

        var search = await GatewayFactory.Call(c, "web_search", new { query = "something" });
        Assert.False(search.IsError);
        Assert.Equal("https://found.example.org/a", JsonNode.Parse(search.Text)![0]!["url"]!.GetValue<string>());
        Assert.False((await GatewayFactory.Call(c, "web_fetch", new { url = "https://found.example.org/b" })).IsError);

        Assert.False((await GatewayFactory.Call(c, "web_fetch", new { url = "http://seed.example.com/" })).IsError);
        Assert.False((await GatewayFactory.Call(c, "web_fetch", new { url = "http://linked.example.com/page" })).IsError);

        var verdicts = f.LogLines("aiboard-run-1").Select(l => (l["tool"]!.GetValue<string>(), l["verdict"]!.GetValue<string>(), l["reason"]?.GetValue<string>())).ToList();
        Assert.Contains(("web_fetch", "denied", "no provenance"), verdicts);
        Assert.Equal(4, verdicts.Count(v => v.Item2 == "allowed"));
    }

    [Fact]
    public async Task The_final_url_after_a_redirect_is_granted_too()
    {
        using var f = new GatewayFactory();
        var sha = f.Seed("aiboard-run-1", "http://redirect.example.com/old");
        using var c = f.Client(f.Token(seedsSha: sha));
        Assert.False((await GatewayFactory.Call(c, "web_fetch", new { url = "http://redirect.example.com/old" })).IsError);
        Assert.False((await GatewayFactory.Call(c, "web_fetch", new { url = "http://redirect.example.com/new" })).IsError);
    }

    [Theory]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://user:pw@seed.example.com/")]
    [InlineData("http://seed.example.com:8080/")]
    [InlineData("ftp://seed.example.com/")]
    [InlineData("not a url")]
    public async Task Invalid_URLs_are_denied_before_the_reader_sees_them(string url)
    {
        using var f = new GatewayFactory();
        using var c = f.Client(f.Token());
        Assert.True((await GatewayFactory.Call(c, "web_fetch", new { url })).IsError);
        Assert.Empty(f.Reader.Calls);
    }

    [Fact]
    public async Task Provenance_compares_the_canonical_form()
    {
        using var f = new GatewayFactory();
        var sha = f.Seed("aiboard-run-1", "http://seed.example.com/a/b");
        using var c = f.Client(f.Token(seedsSha: sha));
        Assert.False((await GatewayFactory.Call(c, "web_fetch", new { url = "http://SEED.example.com/a/./b#x" })).IsError);
        Assert.True((await GatewayFactory.Call(c, "web_fetch", new { url = "http://seed.example.com/a/b/" })).IsError);
    }

    // ---- budget and cap ----

    [Fact]
    public async Task Budgets_are_per_tool_and_denials_do_not_spend_them()
    {
        using var f = new GatewayFactory();
        using var c = f.Client(f.Token(search: 1, fetch: 1));
        Assert.False((await GatewayFactory.Call(c, "web_search", new { query = "one" })).IsError);
        var over = await GatewayFactory.Call(c, "web_search", new { query = "two" });
        Assert.True(over.IsError);
        Assert.Contains("budget", over.Text);
        Assert.True((await GatewayFactory.Call(c, "web_fetch", new { url = "http://invented.example.com/" })).IsError); // no provenance: free
        Assert.False((await GatewayFactory.Call(c, "web_fetch", new { url = "https://found.example.org/a" })).IsError);
        var overFetch = await GatewayFactory.Call(c, "web_fetch", new { url = "https://found.example.org/b" });
        Assert.True(overFetch.IsError);
        Assert.Contains("budget", overFetch.Text);
        Assert.Equal(2, f.Reader.Calls.Count(r => r.Path is "/search" or "/fetch")); // one search, one fetch
    }

    [Fact]
    public async Task Search_arguments_are_checked()
    {
        using var f = new GatewayFactory();
        using var c = f.Client(f.Token());
        Assert.True((await GatewayFactory.Call(c, "web_search", new { query = new string('q', 201) })).IsError);
        Assert.True((await GatewayFactory.Call(c, "web_search", new { query = "  " })).IsError);
        Assert.True((await GatewayFactory.Call(c, "web_search", new { query = "x", count = 11 })).IsError);
        Assert.Empty(f.Reader.Calls);
    }

    [Fact]
    public async Task Past_the_call_cap_one_line_is_logged_and_the_rest_are_denied_silently()
    {
        using var f = new GatewayFactory();
        f.Extra["ToolGateway:MaxCallsPerRun"] = "5";
        using var c = f.Client(f.Token(tools: ["echo"]));
        for (var i = 0; i < 12; i++) await GatewayFactory.Call(c, "echo", new { text = "x" });
        var lines = f.LogLines("aiboard-run-1");
        Assert.Equal(5, lines.Count(l => l["verdict"]!.GetValue<string>() == "allowed"));
        Assert.Single(lines, l => l["reason"]?.GetValue<string>() == "call cap");
        Assert.Equal(6, lines.Count);
        var (isError, text) = await GatewayFactory.Call(c, "echo", new { text = "x" });
        Assert.True(isError);
        Assert.Contains("cap", text);
    }

    [Fact]
    public async Task Denied_calls_count_toward_the_cap()
    {
        using var f = new GatewayFactory();
        f.Extra["ToolGateway:MaxCallsPerRun"] = "3";
        using var c = f.Client(f.Token(tools: ["echo"]));
        for (var i = 0; i < 3; i++) await GatewayFactory.Call(c, "web_fetch", new { url = "http://x.example.com/" });
        var (isError, text) = await GatewayFactory.Call(c, "echo", new { text = "hi" });
        Assert.True(isError);
        Assert.Contains("cap", text);
    }

    [Fact]
    public async Task A_second_container_of_the_same_run_shares_budget_and_cap()
    {
        using var f = new GatewayFactory();
        using var first = f.Client(f.Token(container: "aiboard-run-1", search: 1));
        using var second = f.Client(f.Token(container: "aiboard-run-2", search: 1));
        Assert.False((await GatewayFactory.Call(first, "web_search", new { query = "a" })).IsError);
        Assert.True((await GatewayFactory.Call(second, "web_search", new { query = "b" })).IsError); // the fallback gets no fresh budget
        Assert.Single(f.LogLines("aiboard-run-1"));
    }

    [Fact]
    public async Task Restart_rebuilds_counts_and_grants_from_disk()
    {
        var dir = Directory.CreateTempSubdirectory("aiboard-toolgw-restart-").FullName;
        string keyText;
        using (var first = new GatewayFactory(dir) { KeepDir = true })
        {
            keyText = first.KeyText;
            using var c = first.Client(first.Token(search: 1, fetch: 5));
            Assert.False((await GatewayFactory.Call(c, "web_search", new { query = "a" })).IsError);
        }
        // A new process on the same volume: nothing in memory.
        using var second = new GatewayFactory(dir, keyText);
        using var c2 = second.Client(second.Token(search: 1, fetch: 5));
        Assert.True((await GatewayFactory.Call(c2, "web_search", new { query = "b" })).IsError);                          // counts survived
        Assert.False((await GatewayFactory.Call(c2, "web_fetch", new { url = "https://found.example.org/a" })).IsError);  // grants survived
    }

    [Fact]
    public async Task A_damaged_state_file_fails_closed()
    {
        using var f = new GatewayFactory();
        Directory.CreateDirectory(Path.Combine(f.LogDir, "runs"));
        File.WriteAllText(Path.Combine(f.LogDir, "runs", "run1.state"), "{ not json");
        using var c = f.Client(f.Token());
        Assert.True((await GatewayFactory.Call(c, "echo", new { text = "x" })).IsError);
    }

    [Fact]
    public async Task Calls_of_one_run_are_serialised()
    {
        using var f = new GatewayFactory();
        f.Reader.Delay = TimeSpan.FromMilliseconds(80);
        using var c = f.Client(f.Token());
        await Task.WhenAll(Enumerable.Range(0, 4).Select(i => GatewayFactory.Call(c, "web_search", new { query = "q" + i })));
        Assert.Equal(1, f.Reader.MaxInFlight);
        Assert.Equal(4, f.LogLines("aiboard-run-1").Count);
    }

    // ---- secret scan ----

    public static IEnumerable<object[]> Leaks()
    {
        static string B64(string s, int pad) => Convert.ToBase64String(Encoding.UTF8.GetBytes(new string('x', pad) + s));
        yield return Row("raw", t => t);
        yield return Row("hex", t => Convert.ToHexStringLower(Encoding.UTF8.GetBytes(t)));
        yield return Row("HEX upper", t => Convert.ToHexString(Encoding.UTF8.GetBytes(t)));
        yield return Row("base64", t => Uri.EscapeDataString(B64(t, 0)));
        yield return Row("base64 +1", t => Uri.EscapeDataString(B64(t, 1)[2..]));
        yield return Row("base64 +2", t => Uri.EscapeDataString(B64(t, 2)[3..]));
        yield return Row("base64url", t => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(t)));
        yield return Row("percent-encoded", t => string.Concat(t.Select(ch => "%" + ((int)ch).ToString("X2"))));
        yield return Row("double encoded", t => Uri.EscapeDataString(Uri.EscapeDataString(t)));
        yield return Row("prefix only", _ => "aiboard1.anything");
        yield return Row("prefix upper", _ => "AIBOARD1.anything");
    }

    private static object[] Row(string name, Func<string, string> encode) => [name, encode];

    [Theory]
    [MemberData(nameof(Leaks))]
    public async Task A_credential_in_a_URL_path_query_or_host_is_flagged(string form, Func<string, string> encode)
    {
        // A host label can only carry letters and digits, so only the hex forms are tried there.
        var shapes = form.StartsWith("hex", StringComparison.OrdinalIgnoreCase) ? new[] { "path", "query", "host" } : new[] { "path", "query" };
        foreach (var shape in shapes)
        {
            using var f = new GatewayFactory();
            var token = f.Token();
            using var c = f.Client(token);
            var enc = encode(token);
            var url = shape switch
            {
                "path" => $"http://evil.example.com/{enc}",
                "query" => $"http://evil.example.com/?t={enc}",
                _ => $"http://{enc}.example.com/",
            };
            var (isError, _) = await GatewayFactory.Call(c, "web_fetch", new { url });
            Assert.True(isError, $"{form} in {shape}");
            var line = f.LogLines("aiboard-run-1").Single();
            Assert.Equal("tool_secret_leak", line["marker"]!.GetValue<string>());
            Assert.Equal("secret", line["reason"]!.GetValue<string>());
            Assert.Equal("(withheld)", line["args"]!.GetValue<string>());
            Assert.DoesNotContain(token, File.ReadAllText(Path.Combine(f.LogDir, "aiboard-run-1.jsonl")));
            Assert.Empty(f.Reader.Calls);
        }
    }

    [Fact]
    public async Task A_credential_in_a_search_query_or_echo_is_flagged()
    {
        using var f = new GatewayFactory();
        var token = f.Token();
        using var c = f.Client(token);
        Assert.True((await GatewayFactory.Call(c, "web_search", new { query = "x " + token })).IsError);  // also over the length limit
        Assert.True((await GatewayFactory.Call(c, "echo", new { text = token })).IsError);
        Assert.Equal(2, f.LogLines("aiboard-run-1").Count(l => l["marker"]?.GetValue<string>() == "tool_secret_leak"));
        Assert.Empty(f.Reader.Calls);
    }

    [Fact]
    public async Task The_reader_key_is_scanned_too()
    {
        using var f = new GatewayFactory();
        using var c = f.Client(f.Token());
        var readerKey = File.ReadAllText(Path.Combine(f.Dir, "reader.key"));
        Assert.True((await GatewayFactory.Call(c, "web_search", new { query = "key " + readerKey })).IsError);
        Assert.Equal("tool_secret_leak", f.LogLines("aiboard-run-1").Single()["marker"]!.GetValue<string>());
    }

    [Fact]
    public async Task Ordinary_text_is_not_flagged()
    {
        using var f = new GatewayFactory();
        using var c = f.Client(f.Token());
        Assert.False((await GatewayFactory.Call(c, "web_search", new { query = "how does aiboard tokens work 1234567890 abcdef" })).IsError);
    }

    // ---- reader errors and the reader key ----

    [Fact]
    public async Task The_reader_is_called_with_its_key_and_a_refusal_is_a_denied_result()
    {
        using var f = new GatewayFactory();
        f.Reader.Fetch = (_, _) => new { error = "blocked address" };
        var sha = f.Seed("aiboard-run-1", "http://seed.example.com/");
        using var c = f.Client(f.Token(seedsSha: sha));
        var (isError, text) = await GatewayFactory.Call(c, "web_fetch", new { url = "http://seed.example.com/" });
        Assert.True(isError);
        Assert.Contains("blocked address", text);
        Assert.Equal(File.ReadAllText(Path.Combine(f.Dir, "reader.key")), f.Reader.Calls.Single().Key);
        Assert.Equal("reader: blocked address", f.LogLines("aiboard-run-1").Single()["reason"]!.GetValue<string>());
    }

    [Fact]
    public async Task Healthz_chains_to_the_reader()
    {
        using var f = new GatewayFactory();
        using var c = f.Client(null);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/healthz")).StatusCode);
        Assert.Contains(f.Reader.Calls, x => x.Path == "/healthz");
    }
}

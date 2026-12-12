using System.Net;
using System.Text;

namespace TaskBoard.WebReader.Tests;

/// <summary>The reader table of docs/plans/P3-3: every refusal the reader promises, with fake DNS and sockets only.</summary>
public class ReaderTableTests
{
    private static byte[] Html(string body) => FakeWeb.Text(200, "text/html; charset=utf-8", body);
    private static byte[] Ok(FakeRequest r) => r.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "") : Html("<p>hello</p>");

    // ---- address ranges (pure filter) ----

    [Theory]
    [InlineData("0.0.0.1")] [InlineData("10.1.2.3")] [InlineData("100.64.0.1")] [InlineData("100.127.255.255")]
    [InlineData("127.0.0.1")] [InlineData("127.255.255.254")] [InlineData("169.254.169.254")] [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")] [InlineData("192.0.0.1")] [InlineData("192.0.2.1")] [InlineData("192.88.99.1")]
    [InlineData("192.168.65.254")] [InlineData("198.18.0.1")] [InlineData("198.19.255.255")] [InlineData("198.51.100.1")]
    [InlineData("203.0.113.1")] [InlineData("224.0.0.1")] [InlineData("239.255.255.255")] [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    public void Blocked_IPv4_ranges(string ip) => Assert.True(new AddressFilter().IsBlocked(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("1.1.1.1")] [InlineData("8.8.8.8")] [InlineData("93.184.216.34")] [InlineData("172.32.0.1")]
    [InlineData("172.15.255.255")] [InlineData("192.169.0.1")] [InlineData("100.63.255.255")] [InlineData("100.128.0.1")]
    [InlineData("198.20.0.1")] [InlineData("223.255.255.255")]
    public void Public_IPv4_is_allowed(string ip) => Assert.False(new AddressFilter().IsBlocked(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("::")] [InlineData("::1")] [InlineData("fc00::1")] [InlineData("fd12::1")] [InlineData("fe80::1")]
    [InlineData("ff02::1")] [InlineData("::ffff:10.0.0.1")] [InlineData("::ffff:8.8.8.8")] [InlineData("::ffff:169.254.169.254")]
    [InlineData("64:ff9b::808:808")] [InlineData("64:ff9b:1::1")] [InlineData("2002::1")] [InlineData("2001::1")]
    [InlineData("2001:db8::1")] [InlineData("3fff::1")] [InlineData("1000::1")]
    public void Blocked_IPv6_ranges(string ip) => Assert.True(new AddressFilter().IsBlocked(IPAddress.Parse(ip)));

    [Fact]
    public void Public_IPv6_alone_is_refused_for_lack_of_an_IPv4_answer()
    {
        var (targets, error) = new AddressFilter().Check([IPAddress.Parse("2606:4700::1111")]);
        Assert.Empty(targets);
        Assert.Equal("no IPv4 address", error);
    }

    [Fact]
    public void The_readers_own_subnets_are_blocked()
    {
        var filter = new AddressFilter([Cidr.Parse("11.22.0.0/16")]);
        Assert.True(filter.IsBlocked(IPAddress.Parse("11.22.33.44")));
        Assert.False(filter.IsBlocked(IPAddress.Parse("11.23.0.1")));
    }

    // ---- DNS ----

    [Fact]
    public async Task Private_answer_is_refused_and_nothing_connects()
    {
        using var r = new TestReader(Ok) { Answers = (_, _) => [IPAddress.Parse("10.0.0.5")] };
        var result = await r.Fetch("http://a.example.com/");
        Assert.Equal("blocked address", result.Error);
        Assert.Empty(r.Connected);
    }

    [Fact]
    public async Task One_public_and_one_private_answer_refuses_the_host()
    {
        using var r = new TestReader(Ok) { Answers = (_, _) => [TestReader.Public, IPAddress.Parse("192.168.1.9")] };
        var result = await r.Fetch("http://a.example.com/");
        Assert.Equal("blocked address", result.Error);
        Assert.Empty(r.Connected);
    }

    [Fact]
    public async Task A_private_IPv6_answer_next_to_a_public_IPv4_refuses_the_host()
    {
        using var r = new TestReader(Ok) { Answers = (_, _) => [TestReader.Public, IPAddress.Parse("::1")] };
        Assert.Equal("blocked address", (await r.Fetch("http://a.example.com/")).Error);
        Assert.Empty(r.Connected);
    }

    [Fact]
    public async Task Only_IPv6_answers_are_refused()
    {
        using var r = new TestReader(Ok) { Answers = (_, _) => [IPAddress.Parse("2606:4700::1111")] };
        Assert.Equal("no IPv4 address", (await r.Fetch("http://a.example.com/")).Error);
    }

    [Fact]
    public async Task A_DNS_answer_that_changes_between_lookups_cannot_redirect_the_connection()
    {
        // First lookup (the robots.txt connection): public. Any later lookup: the metadata address. Each connection looks
        // up once and connects to the address it checked, so the changed answer is refused and never connected to.
        using var r = new TestReader(Ok) { Answers = (_, n) => n == 1 ? [TestReader.Public] : [IPAddress.Parse("169.254.169.254")] };
        var result = await r.Fetch("http://rebind.example.com/");
        Assert.Equal("blocked address", result.Error);
        Assert.Single(r.Connected);
        Assert.All(r.Connected, a => Assert.Equal(TestReader.Public, a));
    }

    [Fact]
    public async Task Each_connection_resolves_once_and_connects_only_to_the_checked_address()
    {
        using var r = new TestReader(Ok);
        Assert.True((await r.Fetch("http://a.example.com/")).Ok);
        Assert.Equal(r.Connected.Count, r.Resolved.Count);
    }

    // ---- URL shape ----

    [Theory]
    [InlineData("http://user:pass@a.example.com/")]
    [InlineData("http://a.example.com:8080/")]
    [InlineData("https://a.example.com:8443/")]
    [InlineData("http://2130706433/")]
    [InlineData("http://0177.0.0.1/")]
    [InlineData("http://0x7f.0.0.1/")]
    [InlineData("http://127.1/")]
    [InlineData("http://[::1]/")]
    [InlineData("http://[::ffff:10.0.0.1]/")]
    [InlineData("http://a.example.com./")]
    [InlineData("http://localhost/")]
    [InlineData("http://printer.local/")]
    [InlineData("http://db.internal/")]
    [InlineData("http://router.home.arpa/")]
    [InlineData("http://host.docker.internal/")]
    [InlineData("http://intranet/")]
    [InlineData("http://example.123/")]
    [InlineData("ftp://a.example.com/")]
    [InlineData("file:///etc/passwd")]
    [InlineData("http://a.example.com\\@evil.example.net/")]
    [InlineData("HTTP://A.EXAMPLE.COM/")]
    [InlineData("http://a.example.com/#frag")]
    public async Task Refused_URL_shapes_never_resolve_or_connect(string url)
    {
        using var r = new TestReader(Ok);
        var result = await r.Fetch(url);
        Assert.NotNull(result.Error);
        Assert.Empty(r.Resolved);
        Assert.Empty(r.Connected);
    }

    // ---- redirects ----

    [Fact]
    public async Task Redirect_to_the_metadata_address_literal_is_refused()
    {
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "") : FakeWeb.Redirect("http://169.254.169.254/latest/meta-data"));
        var result = await r.Fetch("http://a.example.com/");
        Assert.Equal("redirect to an unsupported address", result.Error);
    }

    [Theory]
    [InlineData("http://a.example.com:443/x")]   // plain text to the TLS port, e.g. from an https page
    [InlineData("https://a.example.com:80/x")]   // TLS to the plain port
    [InlineData("http://a.example.com:8080/x")]
    [InlineData("https://a.example.com:8443/x")]
    [InlineData("http://user@a.example.com/x")]
    [InlineData("ftp://a.example.com/x")]
    [InlineData("http://[::1]:80/x")]
    public async Task Redirect_with_a_mixed_scheme_and_port_or_an_odd_form_is_refused_and_never_connected(string location)
    {
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "") : FakeWeb.Redirect(location));
        var result = await r.Fetch("http://a.example.com/");
        Assert.Equal("redirect to an unsupported address", result.Error);
        Assert.Equal(1, r.Web.Requests.Count(q => q.Path != "/robots.txt")); // only the first hop was ever requested
    }

    [Fact]
    public async Task Redirect_with_a_backslash_is_refused_whichever_way_it_is_read()
    {
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "") : FakeWeb.Redirect("http://a.example.com\\@b.example.com/x"));
        var result = await r.Fetch("http://a.example.com/");
        Assert.NotNull(result.Error);
        Assert.Equal(1, r.Web.Requests.Count(q => q.Path != "/robots.txt"));
    }

    [Fact]
    public async Task Redirect_to_a_name_that_resolves_to_a_private_address_is_refused()
    {
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "") : FakeWeb.Redirect("http://sneaky.example.com/"))
        {
            Answers = (host, _) => host == "sneaky.example.com" ? [IPAddress.Parse("169.254.169.254")] : [TestReader.Public],
        };
        var result = await r.Fetch("http://a.example.com/");
        Assert.Equal("blocked address", result.Error);
        Assert.DoesNotContain(IPAddress.Parse("169.254.169.254"), r.Connected);
    }

    [Fact]
    public async Task Redirect_loop_stops_after_five_hops()
    {
        var n = 0;
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "") : FakeWeb.Redirect("/hop" + Interlocked.Increment(ref n)));
        var result = await r.Fetch("http://a.example.com/");
        Assert.Equal("too many redirects", result.Error);
        Assert.Equal(6, r.Web.Requests.Count(q => q.Path != "/robots.txt"));
    }

    [Fact]
    public async Task A_redirect_is_followed_when_it_stays_public()
    {
        using var r = new TestReader(req => req.Path switch
        {
            "/robots.txt" => FakeWeb.Text(404, "text/plain", ""),
            "/old" => FakeWeb.Redirect("/new#section"),
            _ => Html("<p>moved here</p>"),
        });
        var result = await r.Fetch("http://a.example.com/old");
        Assert.True(result.Ok, result.Error);
        Assert.Equal("http://a.example.com/new", result.FinalUrl);
        Assert.Equal("moved here", result.Text);
    }

    // ---- bodies ----

    [Fact]
    public async Task A_six_megabyte_decompressed_gzip_bomb_is_refused()
    {
        var bomb = FakeWeb.Gzip(new byte[6 * 1024 * 1024]);
        Assert.True(bomb.Length < 100 * 1024); // tiny on the wire
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "")
            : FakeWeb.Response(200, "text/plain", bomb, ("Content-Encoding", "gzip")));
        Assert.Equal("page is too large", (await r.Fetch("http://a.example.com/")).Error);
    }

    [Fact]
    public async Task A_gzip_body_under_the_cap_is_decoded()
    {
        var body = FakeWeb.Gzip(Encoding.UTF8.GetBytes("plain text body"));
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "")
            : FakeWeb.Response(200, "text/plain", body, ("Content-Encoding", "gzip")));
        Assert.Equal("plain text body", (await r.Fetch("http://a.example.com/")).Text);
    }

    [Fact]
    public async Task Declared_length_over_the_cap_is_refused_without_reading()
    {
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "")
            : Encoding.ASCII.GetBytes("HTTP/1.1 200 X\r\nContent-Type: text/plain\r\nContent-Length: 99999999\r\nConnection: close\r\n\r\n"));
        Assert.Equal("page is too large", (await r.Fetch("http://a.example.com/")).Error);
    }

    [Fact]
    public async Task An_unknown_content_encoding_is_refused()
    {
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "")
            : FakeWeb.Response(200, "text/plain", [1, 2, 3], ("Content-Encoding", "br")));
        Assert.Equal("unsupported content encoding", (await r.Fetch("http://a.example.com/")).Error);
    }

    [Theory]
    [InlineData("application/xml")] [InlineData("text/xml")] [InlineData("image/png")] [InlineData("application/pdf")]
    [InlineData("application/octet-stream")] [InlineData("application/xhtml+xml")] [InlineData("")]
    public async Task Other_content_types_are_unsupported(string type)
    {
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "")
            : FakeWeb.Text(200, type, "<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY a SYSTEM \"file:///etc/passwd\">]><x>&a;</x>"));
        Assert.Equal("unsupported type", (await r.Fetch("http://a.example.com/")).Error);
    }

    [Fact]
    public async Task Non_success_statuses_are_error_values()
    {
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "") : FakeWeb.Text(404, "text/html", "<p>nope</p>"));
        Assert.Equal("http 404", (await r.Fetch("http://a.example.com/gone")).Error);
    }

    [Fact]
    public async Task Alt_Svc_is_ignored_and_every_connection_still_goes_through_the_checked_connector()
    {
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "")
            : FakeWeb.Text(200, "text/plain", "ok", ("Alt-Svc", "h3=\":443\"; ma=86400, h2=\"evil.example.net:443\"")));
        Assert.True((await r.Fetch("http://a.example.com/")).Ok);
        Assert.True((await r.Fetch("http://a.example.com/again")).Ok);
        Assert.Equal(r.Web.Requests.Count, r.Connected.Count); // one connection per request, none opened outside the callback
        Assert.DoesNotContain(r.Web.Requests, q => q.Host.Contains("evil"));
    }

    [Fact]
    public async Task The_request_is_a_bare_GET_with_our_user_agent_and_no_credentials()
    {
        using var r = new TestReader(Ok);
        Assert.True((await r.Fetch("http://a.example.com/page?q=1")).Ok);
        var page = r.Web.Requests.Single(q => q.Path == "/page?q=1");
        Assert.Equal("aiboard-research/1", page.Headers["User-Agent"]);
        Assert.DoesNotContain("Authorization", page.Headers.Keys);
        Assert.DoesNotContain("Cookie", page.Headers.Keys);
        Assert.Equal("gzip", page.Headers["Accept-Encoding"]);
    }

    [Fact]
    public void Handler_ignores_proxies_cookies_and_redirects()
    {
        var saved = new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" }.ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var k in saved.Keys) Environment.SetEnvironmentVariable(k, "http://127.0.0.1:9");
            var connect = new SafeConnect(new AddressFilter(), SafeConnect.SystemResolver, SafeConnect.SystemConnector);
            using var handler = connect.CreateHandler(TimeSpan.FromSeconds(5));
            Assert.False(handler.UseProxy);
            Assert.Null(handler.Proxy);
            Assert.False(handler.UseCookies);
            Assert.False(handler.AllowAutoRedirect);
            Assert.Equal(DecompressionMethods.None, handler.AutomaticDecompression);
            Assert.Equal(64, handler.MaxResponseHeadersLength);
            Assert.NotNull(handler.ConnectCallback);
        }
        finally { foreach (var (k, v) in saved) Environment.SetEnvironmentVariable(k, v); }
    }

    [Fact]
    public async Task A_proxy_variable_in_the_environment_does_not_divert_a_fetch()
    {
        var saved = Environment.GetEnvironmentVariable("HTTP_PROXY");
        try
        {
            Environment.SetEnvironmentVariable("HTTP_PROXY", "http://127.0.0.1:9");
            using var r = new TestReader(Ok);
            var result = await r.Fetch("http://a.example.com/");
            Assert.True(result.Ok, result.Error);
        }
        finally { Environment.SetEnvironmentVariable("HTTP_PROXY", saved); }
    }

    // ---- robots ----

    [Fact]
    public async Task Robots_disallow_for_the_star_group_blocks_the_path_but_not_others()
    {
        using var r = new TestReader(req => req.Path == "/robots.txt"
            ? FakeWeb.Text(200, "text/plain", "User-agent: *\nDisallow: /private\n")
            : Html("<p>fine</p>"));
        Assert.Equal("blocked by robots.txt", (await r.Fetch("http://a.example.com/private/x")).Error);
        Assert.True((await r.Fetch("http://a.example.com/public")).Ok);
        Assert.Equal(1, r.Web.Requests.Count(q => q.Path == "/robots.txt")); // cached for the run
    }

    [Fact]
    public async Task A_group_naming_our_agent_wins_over_the_star_group()
    {
        using var r = new TestReader(req => req.Path == "/robots.txt"
            ? FakeWeb.Text(200, "text/plain", "User-agent: *\nDisallow: /\n\nUser-agent: aiboard-research\nDisallow: /secret\n")
            : Html("<p>fine</p>"));
        Assert.True((await r.Fetch("http://a.example.com/ok")).Ok);
        Assert.Equal("blocked by robots.txt", (await r.Fetch("http://a.example.com/secret")).Error);
    }

    [Fact]
    public async Task A_failing_robots_read_means_allowed()
    {
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(500, "text/plain", "boom") : Html("<p>fine</p>"));
        Assert.True((await r.Fetch("http://a.example.com/x")).Ok);
    }

    [Fact]
    public async Task Robots_is_cached_per_run_not_across_runs()
    {
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "") : Html("<p>x</p>"));
        await r.Fetch("http://a.example.com/a", run: "run1");
        await r.Fetch("http://a.example.com/b", run: "run1");
        await r.Fetch("http://a.example.com/c", run: "run2");
        Assert.Equal(2, r.Web.Requests.Count(q => q.Path == "/robots.txt"));
    }

    [Fact]
    public async Task The_robots_fetch_obeys_the_same_address_rules()
    {
        using var r = new TestReader(Ok) { Answers = (_, _) => [IPAddress.Parse("10.1.1.1")] };
        await r.Fetch("http://a.example.com/");
        Assert.Empty(r.Connected);
    }

    // ---- HTML and text ----

    [Fact]
    public async Task Html_becomes_text_and_links_are_extracted_absolute_and_canonical()
    {
        const string page = """
            <html><head><title>Doc</title><style>p{color:red}</style><script>var x = "<p>no</p>";</script></head>
            <body><h1>Heading</h1><p>First &amp; second.</p><!-- hidden -->
            <ul><li>one</li><li>two</li></ul>
            <a href="/rel?x=1#frag">rel</a> <a href="HTTP://Other.Example.com:80/p">abs</a>
            <a href="javascript:alert(1)">js</a> <a href="mailto:a@b.c">mail</a> <a href="http://127.0.0.1/">ip</a>
            <a href="http://u:p@a.example.com/">userinfo</a> <a href="/rel?x=1">dup</a></body></html>
            """;
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "") : Html(page));
        var result = await r.Fetch("http://a.example.com/dir/page");
        Assert.True(result.Ok, result.Error);
        Assert.Contains("Heading", result.Text);
        Assert.Contains("First & second.", result.Text);
        Assert.Contains("one\ntwo", result.Text);
        Assert.DoesNotContain("color:red", result.Text);
        Assert.DoesNotContain("no</p>", result.Text);
        Assert.DoesNotContain("hidden", result.Text);
        Assert.Equal(["http://a.example.com/rel?x=1", "http://other.example.com/p"], result.Links);
    }

    [Fact]
    public async Task Text_is_cut_at_maxChars_and_flagged()
    {
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "") : FakeWeb.Text(200, "text/plain", new string('a', 500)));
        var result = await r.Fetch("http://a.example.com/", maxChars: 100);
        Assert.Equal(100, result.Text!.Length);
        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task Json_is_returned_as_text_and_control_characters_are_stripped()
    {
        using var r = new TestReader(req => req.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "") : FakeWeb.Text(200, "application/json", "{\"a\":\u0000\u001b[31m1}\ttab\nline"));
        var result = await r.Fetch("http://a.example.com/data.json");
        Assert.Equal("{\"a\":[31m1}\ttab\nline".Replace("\u001b", ""), result.Text);
    }

    [Fact]
    public void Charsets_outside_the_allowlist_decode_as_utf8_and_windows_1252_works()
    {
        Assert.Equal("café", BodyReader.Decode(Encoding.UTF8.GetBytes("café"), "x-weird"));
        Assert.Equal("café", BodyReader.Decode([0x63, 0x61, 0x66, 0xE9], "windows-1252"));
        Assert.Equal("café", BodyReader.Decode([0x63, 0x61, 0x66, 0xE9], "ISO-8859-1"));
        Assert.Equal("hi", BodyReader.Decode(Encoding.Unicode.GetBytes("hi"), "utf-16"));
    }

    [Fact]
    public void Meta_charset_is_ignored()
    {
        // A page cannot pick its own decoder: the body is decoded before the HTML is parsed.
        var bytes = Encoding.UTF8.GetBytes("<meta charset=\"utf-16\"><p>café</p>");
        Assert.Contains("café", BodyReader.Decode(bytes, "utf-8"));
    }

    [Fact]
    public void Markup_nested_beyond_the_depth_cap_is_refused()
    {
        var deep = string.Concat(Enumerable.Repeat("<div>", 300)) + "x";
        var ex = Assert.Throws<ReaderException>(() => HtmlText.Convert(deep, "http://a.example.com/", maxDepth: 256));
        Assert.Contains("nested too deeply", ex.Message);
        HtmlText.Convert(string.Concat(Enumerable.Repeat("<div>", 200)) + "x", "http://a.example.com/", maxDepth: 256);
    }

    [Fact]
    public void The_cpu_budget_stops_a_pathological_page()
    {
        var many = string.Concat(Enumerable.Repeat("<b>x</b>", 20000));
        var ex = Assert.Throws<ReaderException>(() => HtmlText.Convert(many, "http://a.example.com/", cpuMilliseconds: -1));
        Assert.Contains("too long", ex.Message);
    }

    [Fact]
    public void Link_extraction_is_capped()
    {
        var html = string.Concat(Enumerable.Range(0, 500).Select(i => $"<a href=\"/p{i}\">x</a>"));
        Assert.Equal(HtmlText.MaxLinks, HtmlText.Convert(html, "http://a.example.com/").Links.Count);
    }

    // ---- host rules ----

    [Theory]
    [InlineData("example.com", true)] [InlineData("a.b.example.co.uk", true)] [InlineData("xn--bcher-kva.example", true)]
    [InlineData("localhost", false)] [InlineData("foo.localhost", false)] [InlineData("x.local", false)]
    [InlineData("x.internal", false)] [InlineData("x.home.arpa", false)] [InlineData("host.docker.internal", false)]
    [InlineData("example", false)] [InlineData("example.c", false)] [InlineData("example.c0m", false)]
    public void Host_rules(string host, bool allowed) => Assert.Equal(allowed, HostRules.RefuseHost(host) is null);
}

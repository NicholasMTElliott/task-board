using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TaskBoard.RunTokens;

namespace TaskBoard.WebReader.Tests;

internal sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<HttpRequestMessage> Seen { get; } = [];
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (Seen) Seen.Add(request);
        return Task.FromResult(respond(request));
    }
}

public sealed class ReaderFactory : WebApplicationFactory<Program>
{
    private readonly string _dir = Directory.CreateTempSubdirectory("aiboard-reader-test-").FullName;
    public string Key { get; } = RunTokenKeyFile.Generate();
    public FakeWeb Web { get; }
    internal StubHandler Search { get; }
    public List<IPAddress> Connected { get; } = [];

    private readonly bool _productionServices;

    /// <param name="productionServices">Keep the real resolver and connector (no test doubles), as the container runs.</param>
    public ReaderFactory(Func<FakeRequest, byte[]>? web = null, Func<HttpRequestMessage, HttpResponseMessage>? search = null, bool productionServices = false)
    {
        _productionServices = productionServices;
        Web = new FakeWeb(web ?? (r => r.Path == "/robots.txt" ? FakeWeb.Text(404, "text/plain", "") : FakeWeb.Text(200, "text/html", "<p>hi there</p><a href=\"/next\">n</a>")));
        Search = new StubHandler(search ?? (_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""
                {"results":[
                  {"url":"https://example.org/a","title":"A","content":"alpha"},
                  {"url":"javascript:alert(1)","title":"bad","content":"x"},
                  {"url":"http://127.0.0.1/","title":"ip","content":"x"},
                  {"url":"https://example.org/b","title":"B","content":"beta"}]}
                """, Encoding.UTF8, "application/json"),
        }));
        File.WriteAllText(Path.Combine(_dir, "key"), Key);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WebReader:KeyFile"] = Path.Combine(_dir, "key"),
        }));
        builder.ConfigureServices(s =>
        {
            if (_productionServices) return;
            s.AddSingleton<HostResolver>((_, _) => Task.FromResult<IPAddress[]>([TestReader.Public]));
            s.AddSingleton<ConnectFunc>(async (address, _, ct) =>
            {
                lock (Connected) Connected.Add(address);
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                await socket.ConnectAsync(new IPEndPoint(IPAddress.Loopback, Web.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            });
            s.AddSingleton<HttpMessageHandler>(Search);
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Web.Dispose();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    public HttpClient Authed()
    {
        var c = CreateClient();
        c.DefaultRequestHeaders.Add("X-Reader-Key", Key);
        return c;
    }
}

public class EndpointTests
{
    [Fact]
    public async Task Requests_without_the_key_are_401_and_nothing_is_fetched()
    {
        using var f = new ReaderFactory();
        using var c = f.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("/fetch", new { url = "http://a.example.com/", run = "r1" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("/search", new { query = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/healthz")).StatusCode);
        c.DefaultRequestHeaders.Add("X-Reader-Key", "x" + f.Key[1..]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("/fetch", new { url = "http://a.example.com/", run = "r1" })).StatusCode);
        Assert.Empty(f.Connected);
    }

    [Fact]
    public async Task Fetch_returns_text_and_links()
    {
        using var f = new ReaderFactory();
        using var c = f.Authed();
        var response = await c.PostAsJsonAsync("/fetch", new { url = "http://a.example.com/", run = "r1", maxChars = 1000 });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("hi there\nn", doc.RootElement.GetProperty("text").GetString());
        Assert.Equal("http://a.example.com/next", doc.RootElement.GetProperty("links")[0].GetString());
        Assert.Equal(200, doc.RootElement.GetProperty("status").GetInt32());
    }

    [Fact]
    public async Task The_service_graph_resolves_without_test_doubles()
    {
        // A refusal that never reaches DNS, so no network is used, but the real resolver, connector and handler are built.
        using var f = new ReaderFactory(productionServices: true);
        using var c = f.Authed();
        var response = await c.PostAsJsonAsync("/fetch", new { url = "http://intranet/", run = "r1" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("host needs at least two labels", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_refused_fetch_is_an_error_value_with_status_200()
    {
        using var f = new ReaderFactory();
        using var c = f.Authed();
        var response = await c.PostAsJsonAsync("/fetch", new { url = "http://169.254.169.254/", run = "r1" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("url is not canonical", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("{\"url\":\"http://a.example.com/\"}")]
    [InlineData("{\"url\":\"http://a.example.com/\",\"run\":\"../x\"}")]
    [InlineData("{\"url\":\"http://a.example.com/\",\"run\":\"r1\",\"maxChars\":40001}")]
    [InlineData("{\"url\":\"http://a.example.com/\",\"run\":\"r1\",\"maxChars\":0}")]
    [InlineData("[1]")]
    [InlineData("not json")]
    public async Task Malformed_fetch_requests_are_400(string body)
    {
        using var f = new ReaderFactory();
        using var c = f.Authed();
        var response = await c.PostAsync("/fetch", new StringContent(body, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Search_returns_canonical_http_hits_only_and_sends_the_real_ip_header()
    {
        using var f = new ReaderFactory();
        using var c = f.Authed();
        var response = await c.PostAsJsonAsync("/search", new { query = "postgres notify", count = 5 });
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var results = doc.RootElement.GetProperty("results");
        Assert.Equal(2, results.GetArrayLength());
        Assert.Equal("https://example.org/a", results[0].GetProperty("url").GetString());
        Assert.Equal("alpha", results[0].GetProperty("snippet").GetString());
        var seen = f.Search.Seen.Single();
        Assert.Equal("127.0.0.1", seen.Headers.GetValues("X-Real-IP").Single());
        Assert.Contains("format=json", seen.RequestUri!.Query);
        Assert.Contains("q=postgres%20notify", seen.RequestUri.Query);
    }

    [Fact]
    public async Task Search_count_limits_the_hits_and_snippets_are_cut()
    {
        var longText = new string('s', 900);
        using var f = new ReaderFactory(search: _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"results\":[{\"url\":\"https://a.example.org/1\",\"title\":\"t\",\"content\":\"" + longText + "\"},{\"url\":\"https://a.example.org/2\",\"title\":\"t\",\"content\":\"y\"}]}", Encoding.UTF8, "application/json"),
        });
        using var c = f.Authed();
        var response = await c.PostAsJsonAsync("/search", new { query = "q", count = 1 });
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var results = doc.RootElement.GetProperty("results");
        Assert.Equal(1, results.GetArrayLength());
        Assert.Equal(SearchClient.MaxSnippetChars, results[0].GetProperty("snippet").GetString()!.Length);
    }

    [Fact]
    public async Task A_failing_search_backend_is_an_error_value()
    {
        using var f = new ReaderFactory(search: _ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        using var c = f.Authed();
        var response = await c.PostAsJsonAsync("/search", new { query = "q" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("search backend answered 500", JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Healthz_follows_the_search_backend()
    {
        using var up = new ReaderFactory(search: _ => new HttpResponseMessage(HttpStatusCode.OK));
        using (var c = up.Authed()) Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/healthz")).StatusCode);
        using var down = new ReaderFactory(search: _ => new HttpResponseMessage(HttpStatusCode.BadGateway));
        using (var c = down.Authed()) Assert.Equal(HttpStatusCode.ServiceUnavailable, (await c.GetAsync("/healthz")).StatusCode);
    }

    [Fact]
    public async Task Unknown_routes_and_methods_are_404()
    {
        using var f = new ReaderFactory();
        using var c = f.Authed();
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/fetch")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/other")).StatusCode);
    }

    [Fact]
    public void Test_allow_cidrs_are_refused_outside_Development()
    {
        var o = new ReaderOptions { TestAllowCidrs = ["127.0.0.0/8"], ListenSubnet = "10.0.0.0/24" };
        Assert.Throws<InvalidOperationException>(() => o.Validate("Production"));
        o.Validate("Development");
        Assert.Throws<InvalidOperationException>(() => new ReaderOptions().Validate("Production")); // no ListenSubnet
    }
}

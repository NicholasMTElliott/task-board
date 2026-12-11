using System.Net;
using System.Text;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using TaskBoard.RunTokens;

namespace TaskBoard.ModelGateway.Tests;

/// <summary>What the fake upstream saw for one forwarded request.</summary>
public sealed record SeenRequest(string Method, string Path, string Query, Dictionary<string, string[]> Headers, byte[] Body);

/// <summary>The gateway in a test server with a fake upstream and temp secret files. Never touches ~/.aiboard.</summary>
public sealed class GatewayFactory : WebApplicationFactory<Program>
{
    public const string RealToken = "real-claude-token-0123456789abcdef";

    private readonly string _dir = Directory.CreateTempSubdirectory("aiboard-gw-test-").FullName;
    private readonly bool _writeToken;
    public byte[] Key { get; } = RandomNumberGenerator.GetBytes(32);
    public string TokenFile => Path.Combine(_dir, "claude.env");
    public string KeyFile => Path.Combine(_dir, "model-gw.key");
    public StringWriter Log { get; } = new();
    public List<SeenRequest> Seen { get; } = [];
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Upstream { get; set; } =
        (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"type\":\"message\"}", Encoding.UTF8, "application/json"),
        });

    private readonly Dictionary<string, string> _settings;

    public GatewayFactory(bool writeToken = true, Dictionary<string, string>? settings = null)
    {
        _writeToken = writeToken;
        _settings = settings ?? [];
        WriteKey();
        WriteToken();
    }

    public void WriteToken(string value = RealToken) =>
        File.WriteAllText(TokenFile, $"CLAUDE_CODE_OAUTH_TOKEN={value}\n");

    private void WriteKey() => File.WriteAllText(KeyFile, System.Buffers.Text.Base64Url.EncodeToString(Key));

    public string Token(string aud = RunClaims.ModelAudience, int seconds = 600, string provider = "claude", byte[]? key = null, string run = "aiboard-run-demo-7-abcd1234") =>
        RunToken.Issue(key ?? Key, new RunClaims(aud, run, 7, "demo", provider, DateTimeOffset.UtcNow.AddSeconds(seconds)));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("ModelGateway:ClaudeTokenFile", _writeToken ? TokenFile : Path.Combine(_dir, "absent.env"));
        builder.UseSetting("ModelGateway:KeyFile", KeyFile);
        builder.UseSetting("ModelGateway:AnthropicUpstream", "http://fake-anthropic:8080");
        foreach (var (k, v) in _settings) builder.UseSetting(k, v);
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TextWriter>(Log);
            services.AddSingleton<IStartupFilter>(new BodyFaultFilter());
            services.AddSingleton<HttpMessageHandler>(new FakeUpstream(this));
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>
    /// A request with the header <c>x-test-body-fault: 413</c> reads a body that throws Kestrel's BadHttpRequestException
    /// (what a chunked body over Kestrel's limit does), which TestServer itself never enforces.
    /// </summary>
    private sealed class BodyFaultFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Headers.TryGetValue("x-test-body-fault", out var code))
                {
                    if (code == "stall") context.Request.Body = new FaultingStream(0); // a sender that never finishes
                    else if (int.TryParse(code, out var status)) context.Request.Body = new FaultingStream(status);
                }
                await nextMiddleware();
            });
            next(app);
        };
    }

    private sealed class FaultingStream(int status) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        // status 0 = stall until cancelled (TestServer's own body pipe does not honour the read token like Kestrel does).
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (status == 0) { await Task.Delay(Timeout.Infinite, cancellationToken); return 0; }
            throw new Microsoft.AspNetCore.Http.BadHttpRequestException("limit", status);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FakeUpstream(GatewayFactory owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers) headers[h.Key] = h.Value.ToArray();
            if (request.Content is not null)
                foreach (var h in request.Content.Headers) headers[h.Key] = h.Value.ToArray();
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            lock (owner.Seen)
                owner.Seen.Add(new SeenRequest(request.Method.Method, request.RequestUri!.AbsolutePath, request.RequestUri.Query, headers, body));
            return await owner.Upstream(request, ct);
        }
    }
}

using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using TaskBoard.ModelGateway;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.Limits.MaxRequestBodySize = new GatewayOptions().MaxBodyBytes; // 16 MB; the handler enforces the configured value too
    k.ConfigureEndpointDefaults(o => o.Protocols = HttpProtocols.Http1);
});

builder.Services.AddOptions<GatewayOptions>().Bind(builder.Configuration.GetSection("ModelGateway"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<Credentials>();
builder.Services.AddSingleton(sp =>
{
    var credentials = sp.GetRequiredService<Credentials>();
    return new GatewayLog(sp.GetService<TextWriter>() ?? Console.Out, // tests register a writer to read the log
        () => new[] { credentials.ClaudeToken, credentials.Key is null ? null : Convert.ToBase64String(credentials.Key),
            credentials.Key is null ? null : System.Buffers.Text.Base64Url.EncodeToString(credentials.Key) }
            .Where(s => s is not null).Select(s => s!),
        sp.GetRequiredService<TimeProvider>());
});
// Tests replace this registration with a fake upstream.
builder.Services.AddSingleton<HttpMessageHandler>(_ => new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseProxy = false,
    UseCookies = false,
    AutomaticDecompression = System.Net.DecompressionMethods.None,
    ConnectTimeout = TimeSpan.FromSeconds(30),
});
builder.Services.AddSingleton(sp => new HttpClient(sp.GetRequiredService<HttpMessageHandler>(), disposeHandler: false)
{
    Timeout = Timeout.InfiniteTimeSpan,
});
builder.Services.AddSingleton<MessagesHandler>();

var app = builder.Build();

app.Services.GetRequiredService<IOptions<GatewayOptions>>().Value.Validate(app.Environment.EnvironmentName);
var credentials = app.Services.GetRequiredService<Credentials>();
var gatewayLog = app.Services.GetRequiredService<GatewayLog>();
gatewayLog.Info(credentials.Ready ? "model gateway ready" : "model gateway started WITHOUT usable secrets: " + credentials.Problem);

var handler = app.Services.GetRequiredService<MessagesHandler>();

// One exact route. Everything else (other paths, other methods, //v1/messages, /v1/messages/batches ...) is a 404.
app.Run(async context =>
{
    var path = context.Request.Path.Value;
    var method = context.Request.Method;
    if (path == "/v1/messages" && HttpMethods.IsPost(method))
    {
        await handler.HandleAsync(context);
    }
    else if (path == "/healthz" && HttpMethods.IsGet(method))
    {
        if (credentials.Ready) { context.Response.StatusCode = 200; await context.Response.WriteAsync("ok"); }
        else await MessagesHandler.WriteGatewayErrorAsync(context.Response, 503, "the model gateway has no usable Claude token or signing key");
    }
    else
    {
        await MessagesHandler.WriteGatewayErrorAsync(context.Response, 404, "not found");
        gatewayLog.Write(new LogEntry("refused-path", "not found", 404, method, path ?? "", null, null, null, null, 0, 0, 0));
    }
});

app.Run();

public partial class Program;

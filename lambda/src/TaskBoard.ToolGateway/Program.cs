using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using TaskBoard.ToolGateway;

// The worker's side door (docker exec): seed lists in, call logs out. No web host.
if (Cli.IsCommand(args))
    return Cli.Run(args, Console.In, Console.OpenStandardOutput(), Console.Error);

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.Limits.MaxRequestBodySize = new GatewayOptions().MaxBodyBytes;
    k.ConfigureEndpointDefaults(o => o.Protocols = HttpProtocols.Http1);
});

builder.Services.AddOptions<GatewayOptions>().Bind(builder.Configuration.GetSection("ToolGateway"));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<Credentials>();
builder.Services.AddSingleton(sp => new ToolStore(sp.GetRequiredService<IOptions<GatewayOptions>>().Value.LogDir));
// Tests replace this registration with a fake reader.
builder.Services.AddSingleton<HttpMessageHandler>(_ => new SocketsHttpHandler
{
    UseProxy = false,
    UseCookies = false,
    AllowAutoRedirect = false,
    AutomaticDecompression = System.Net.DecompressionMethods.None,
    ConnectTimeout = TimeSpan.FromSeconds(10),
});
builder.Services.AddSingleton(sp => new HttpClient(sp.GetRequiredService<HttpMessageHandler>(), disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan });
builder.Services.AddSingleton<ReaderClient>();
builder.Services.AddSingleton<McpHandler>();
builder.Services.AddHostedService<PruneService>();

var app = builder.Build();

app.Services.GetRequiredService<IOptions<GatewayOptions>>().Value.Validate();
var credentials = app.Services.GetRequiredService<Credentials>();
var handler = app.Services.GetRequiredService<McpHandler>();
var reader = app.Services.GetRequiredService<ReaderClient>();
var store = app.Services.GetRequiredService<ToolStore>();
app.Logger.LogWarning("{Message}", credentials.Ready ? "tool gateway ready" : "tool gateway started WITHOUT usable keys: " + credentials.Problem);

app.Run(async context =>
{
    var path = context.Request.Path.Value;
    var method = context.Request.Method;
    if (path == "/mcp")
    {
        if (HttpMethods.IsPost(method)) await handler.HandleAsync(context);
        else
        {
            context.Response.Headers.Allow = "POST";
            await McpHandler.WriteStatus(context, 405, "method not allowed");
        }
    }
    else if (path == "/healthz" && HttpMethods.IsGet(method))
    {
        if (!credentials.Ready) await McpHandler.WriteStatus(context, 503, "the tool gateway has no usable keys");
        else if (!store.Writable()) await McpHandler.WriteStatus(context, 503, "the log volume is not writable");
        else if (!await reader.HealthyAsync(context.RequestAborted)) await McpHandler.WriteStatus(context, 503, "the web reader is not healthy");
        else { context.Response.StatusCode = 200; await context.Response.WriteAsync("ok"); }
    }
    else await McpHandler.WriteStatus(context, 404, "not found");
});

app.Run();
return 0;

public partial class Program;

/// <summary>Removes log files nobody collected (a run whose worker died) after two days.</summary>
public sealed class PruneService(ToolStore store, IOptions<GatewayOptions> options, TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var age = TimeSpan.FromHours(options.Value.PruneAfterHours);
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try { store.Prune(age, clock.GetUtcNow()); }
            catch (IOException) { }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

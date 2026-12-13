using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using TaskBoard.Api.Auth;
using TaskBoard.Api.Board;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<AccessOptions>(builder.Configuration.GetSection(AccessOptions.SectionName));
builder.Services.AddHttpClient(CloudflareAccessSigningKeys.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<IAccessSigningKeys, CloudflareAccessSigningKeys>(); // singleton: holds the key cache

builder.Services.AddAuthentication(AccessAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, AccessAuthenticationHandler>(AccessAuthenticationHandler.SchemeName, _ => { });

var access = builder.Configuration.GetSection(AccessOptions.SectionName).Get<AccessOptions>() ?? new AccessOptions();

// Fail closed: every endpoint needs an allowlisted user unless it opts out explicitly.
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .RequireAssertion(ctx => access.IsAllowed(ctx.User))
        .Build());

// The password comes from a file, never from git (docs/WebBoard.md, "Database password").
var database = TaskBoard.Board.DatabaseConnection.Resolve(builder.Configuration);
builder.Services.AddSingleton(database);
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(database.ConnectionString));
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.Configure<TaskBoard.Api.Live.LiveOptions>(builder.Configuration.GetSection(TaskBoard.Api.Live.LiveOptions.SectionName));
builder.Services.AddSingleton<TaskBoard.Api.Live.LiveHub>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TaskBoard.Api.Live.LiveHub>());
builder.Services.Configure<TaskBoard.Api.Board.WorkersOptions>(builder.Configuration.GetSection(TaskBoard.Api.Board.WorkersOptions.SectionName));
builder.Services.AddHostedService<TaskBoard.Api.Board.WorkerSweeper>();
builder.Services.AddSingleton<TaskBoard.Board.Steps.PgStepStore>();
// P4-3 quota: the same account labels and rule as the worker (Quota:ClaudeAccount / Quota:CodexAccount in config).
builder.Services.AddSingleton(TaskBoard.Board.Quota.QuotaAccounts.FromConfiguration(builder.Configuration));
builder.Services.AddSingleton<TaskBoard.Board.Quota.PgHarnessQuota>();
builder.Services.AddSingleton<TaskBoard.Board.Claims.PgWorkers>(); // P4-2: the live workers' capabilities, for "waiting for a worker with ..."
builder.Services.AddSingleton<TaskBoard.Board.Resources.PgResourceReader>(); // P4-4: the resource leases, for "waiting for a free Claude slot" and the Workers screen
builder.Services.AddSingleton<TaskBoard.Board.Quota.PgQuotaDecisions>();
builder.Services.AddSingleton<TaskBoard.Board.Questions.PgQuestionStore>();
builder.Services.AddSingleton(new TaskBoard.Board.Artifacts.FileArtifactStore(
    TaskBoard.Board.Artifacts.FileArtifactStore.ResolveRoot(builder.Configuration[TaskBoard.Board.Artifacts.FileArtifactStore.SectionKey])));
builder.Services.AddSingleton(sp => WorkflowColumns.Load(
    builder.Configuration["WorkflowConfigPath"], builder.Environment.ContentRootPath,
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("Workflow")));

var devLogin = builder.Environment.IsDevelopment() && !string.IsNullOrWhiteSpace(access.DevUser);
if (devLogin)
    builder.Services.AddSingleton(new DevLoginKey(
        string.IsNullOrWhiteSpace(access.DevKey) ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) : access.DevKey));

var app = builder.Build();

if (!devLogin && (!access.IsConfigured || access.AllowedEmails.Length == 0))
    throw new InvalidOperationException(
        $"{AccessOptions.SectionName}:TeamDomain, :Audience and :AllowedEmails are required " +
        "(DevUser is allowed only in Development).");
HarnessAuth.EnsureAllowed(builder.Configuration, access); // D19: one person per subscription
_ = app.Services.GetRequiredService<WorkflowColumns>(); // fail at startup if the workflow file is missing

// A wrong or missing password fails here with a message that says what to do. An unreachable database does not:
// the API starts and its queries fail until Postgres is back.
try
{
    using var probeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    await using var probe = await app.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(probeTimeout.Token);
}
catch (Exception e) when (database.Describe(e) is { } message)
{
    throw new InvalidOperationException(message);
}
catch (Exception e) when (e is NpgsqlException or TimeoutException or OperationCanceledException or System.Net.Sockets.SocketException)
{
    app.Logger.LogWarning("The database is not reachable yet ({Type}). The API starts anyway.", e.GetType().Name);
}

app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data:; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";
    h.XContentTypeOptions = "nosniff";
    h["Referrer-Policy"] = "no-referrer";

    // CSRF: state-changing requests must come from this site's own pages.
    if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method) && !HttpMethods.IsOptions(ctx.Request.Method))
    {
        var site = ctx.Request.Headers["Sec-Fetch-Site"].ToString();
        var origin = ctx.Request.Headers.Origin.ToString();
        // Without Sec-Fetch-Site, fall back to Origin: it must equal this request's own origin (scheme,
        // host and port) or the configured public origin (the tunnel terminates TLS, so the browser's
        // https origin differs from the http request the API sees).
        var sameOrigin = site is "same-origin" or "none" ||
            (site.Length == 0 && (origin.Length == 0 ||
                Uri.TryCreate(origin, UriKind.Absolute, out var o) &&
                (SameOrigin(o, $"{ctx.Request.Scheme}://{ctx.Request.Host.Value}") ||
                 (access.PublicOrigin is { Length: > 0 } pub && SameOrigin(o, pub)))));
        if (!sameOrigin)
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
    }
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles(); // built React UI in wwwroot (index.html itself is public; all data is behind /api)
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/healthz", () => Results.Ok("ok")).AllowAnonymous();

if (devLogin)
{
    var key = app.Services.GetRequiredService<DevLoginKey>();
    // A key from config was chosen by whoever started the API (e.g. start.ps1): never write it to the log.
    if (string.IsNullOrWhiteSpace(access.DevKey))
        app.Logger.LogWarning("Dev login enabled for {User}. Open http://127.0.0.1:5080/dev-login?key={Key}", access.DevUser, key.Value);
    else
        app.Logger.LogWarning("Dev login enabled for {User} with the configured dev key (not logged).", access.DevUser);
    app.MapGet("/dev-login", (string? key, HttpContext ctx, DevLoginKey expected) =>
    {
        if (!expected.Matches(key)) return Results.NotFound();
        ctx.Response.Cookies.Append(DevLoginKey.CookieName, expected.Value,
            new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/" });
        return Results.Redirect("/");
    }).AllowAnonymous();
}

BoardApi.Map(app);
app.Map("/api/{**rest}", () => Results.NotFound()); // unknown API paths: authenticated 404, never the SPA
app.MapFallbackToFile("index.html").AllowAnonymous();

app.Run();

static bool SameOrigin(Uri origin, string expected) =>
    Uri.TryCreate(expected, UriKind.Absolute, out var e) &&
    string.Equals(origin.GetLeftPart(UriPartial.Authority), e.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase);

public partial class Program;

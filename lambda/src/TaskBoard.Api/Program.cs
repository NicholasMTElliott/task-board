using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Npgsql;
using TaskBoard.Api.Auth;
using TaskBoard.Api.Board;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<AccessOptions>(builder.Configuration.GetSection(AccessOptions.SectionName));
builder.Services.AddHttpClient(CloudflareAccessSigningKeys.HttpClientName);
builder.Services.AddSingleton<IAccessSigningKeys, CloudflareAccessSigningKeys>(); // singleton: holds the key cache

builder.Services.AddAuthentication(AccessAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, AccessAuthenticationHandler>(AccessAuthenticationHandler.SchemeName, _ => { });

// Fail closed: every endpoint needs an authenticated user unless it opts out explicitly.
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

var connectionString = builder.Configuration["Database:ConnectionString"]
    ?? throw new InvalidOperationException("Database:ConnectionString is required.");
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton(sp => WorkflowColumns.Load(
    builder.Configuration["WorkflowConfigPath"], sp.GetRequiredService<ILoggerFactory>().CreateLogger("Workflow")));

var app = builder.Build();

var access = builder.Configuration.GetSection(AccessOptions.SectionName).Get<AccessOptions>() ?? new AccessOptions();
if (!access.IsConfigured && !(app.Environment.IsDevelopment() && !string.IsNullOrWhiteSpace(access.DevUser)))
    throw new InvalidOperationException(
        $"{AccessOptions.SectionName}:TeamDomain and :Audience are required (DevUser is allowed only in Development).");

app.UseDefaultFiles();
app.UseStaticFiles(); // built React UI in wwwroot (index.html itself is public; all data is behind /api)
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/healthz", () => Results.Ok("ok")).AllowAnonymous();
BoardApi.Map(app);
app.MapFallbackToFile("index.html").AllowAnonymous();

app.Run();

public partial class Program;

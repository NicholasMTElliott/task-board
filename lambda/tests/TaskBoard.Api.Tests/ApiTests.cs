using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using TaskBoard.Api.Auth;

namespace TaskBoard.Api.Tests;

public sealed class TestKeys : IAccessSigningKeys
{
    public static readonly RsaSecurityKey Good = new(RSA.Create(2048)) { KeyId = "good" };
    public static readonly RsaSecurityKey Other = new(RSA.Create(2048)) { KeyId = "other" };
    public Task<IReadOnlyList<SecurityKey>> GetKeysAsync(bool forceRefresh, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<SecurityKey>>([Good]);
}

public sealed class CapturingLoggerProvider(List<string> sink) : Microsoft.Extensions.Logging.ILoggerProvider
{
    public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Capture(sink);
    public void Dispose() { }

    private sealed class Capture(List<string> sink) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (sink) sink.Add(formatter(state, exception));
        }
    }
}

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public const string Team = "test-team.cloudflareaccess.com";
    public const string Aud = "aud-1234";

    public static string ConnectionString =>
        Environment.GetEnvironmentVariable("TASKBOARD_TEST_PG_CONNECTION")
        ?? "Host=localhost;Port=5432;Database=aiboard;Username=aiboard;Password=aiboard;Include Error Detail=true";

    /// <summary>AIBOARD_TEST_REQUIRE_DB=1 (CI): an unusable test database fails the test instead of skipping it.</summary>
    public static void FailIfDbRequired(Exception cause)
    {
        if (Environment.GetEnvironmentVariable("AIBOARD_TEST_REQUIRE_DB") == "1")
            throw new InvalidOperationException("AIBOARD_TEST_REQUIRE_DB=1 but the test database is not usable: " + cause.Message, cause);
    }

    public string HostEnvironment { get; init; } = "Production";
    public string? DevUser { get; init; }
    public string? DevKey { get; init; }
    public List<string> Logs { get; } = [];
    public string[] Allowed { get; init; } = ["owner@example.com"];
    /// <summary>A workflow file to use instead of the repo's workflow.steps.json.</summary>
    public string? WorkflowPath { get; init; }

    /// <summary>Extra configuration (e.g. <c>LiveUpdates:CoalesceMs</c>).</summary>
    public Dictionary<string, string> Settings { get; init; } = [];
    /// <summary>Replaces the host's <see cref="TimeProvider"/> (live stream timers).</summary>
    public TimeProvider? Time { get; init; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(HostEnvironment);
        foreach (var (k, v) in Settings) builder.UseSetting(k, v);
        if (Time is { } time) builder.ConfigureTestServices(s => s.AddSingleton(time));
        builder.UseSetting("CloudflareAccess:TeamDomain", Team);
        builder.UseSetting("CloudflareAccess:Audience", Aud);
        if (DevUser is not null) builder.UseSetting("CloudflareAccess:DevUser", DevUser);
        if (DevKey is not null) builder.UseSetting("CloudflareAccess:DevKey", DevKey);
        for (var i = 0; i < Allowed.Length; i++) builder.UseSetting($"CloudflareAccess:AllowedEmails:{i}", Allowed[i]);
        builder.UseSetting("Database:ConnectionString", ConnectionString);
        builder.UseSetting("WorkflowConfigPath", WorkflowPath ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../workflow.steps.json")));
        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton<IAccessSigningKeys, TestKeys>();
            s.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(new CapturingLoggerProvider(Logs));
        });
    }

    public static string Token(string? email = "owner@example.com", string aud = Aud, string issuer = "https://" + Team,
        RsaSecurityKey? key = null, DateTime? expires = null, DateTime? notBefore = null, bool noExpiry = false,
        SigningCredentials? credentials = null)
    {
        var claims = new Dictionary<string, object>();
        if (email is not null) claims["email"] = email;
        var now = DateTime.UtcNow;
        var exp = expires ?? now.AddMinutes(10);
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = aud,
            Claims = claims,
            IssuedAt = now.AddMinutes(-20),
            NotBefore = notBefore ?? now.AddMinutes(-20),
            Expires = noExpiry ? null : exp,
            SigningCredentials = credentials ?? new SigningCredentials(key ?? TestKeys.Good, SecurityAlgorithms.RsaSha256),
        });
    }

    public HttpClient ClientWith(string? token)
    {
        var c = CreateClient();
        if (token is not null) c.DefaultRequestHeaders.Add(AccessAuthenticationHandler.HeaderName, token);
        return c;
    }
}

public class AuthTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task NoToken_Returns401()
    {
        var r = await factory.ClientWith(null).GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    public static TheoryData<string, string> BadTokens => new()
    {
        { "garbage", "not-a-jwt" },
        { "wrong signing key", ApiFactory.Token(key: TestKeys.Other) },
        { "wrong audience", ApiFactory.Token(aud: "someone-elses-app") },
        { "wrong issuer", ApiFactory.Token(issuer: "https://evil.cloudflareaccess.com") },
        { "expired", ApiFactory.Token(expires: DateTime.UtcNow.AddMinutes(-5)) },
        { "no email", ApiFactory.Token(email: null) },
        { "no expiry", ApiFactory.Token(noExpiry: true) },
        { "not valid yet", ApiFactory.Token(notBefore: DateTime.UtcNow.AddMinutes(10), expires: DateTime.UtcNow.AddMinutes(20)) },
        { "HS256 signed with the RSA public key", ApiFactory.Token(credentials: new SigningCredentials(
            new SymmetricSecurityKey(TestKeys.Good.Rsa.ExportSubjectPublicKeyInfo()), SecurityAlgorithms.HmacSha256)) },
    };

    [Theory]
    [MemberData(nameof(BadTokens))]
    public async Task BadToken_Returns401(string why, string token)
    {
        var r = await factory.ClientWith(token).GetAsync("/api/me");
        Assert.True(r.StatusCode == HttpStatusCode.Unauthorized, $"{why}: got {(int)r.StatusCode}");
    }

    [Fact]
    public async Task UnsignedAlgNone_Returns401()
    {
        var parts = ApiFactory.Token().Split('.');
        var none = Base64UrlEncoder.Encode("{\"alg\":\"none\",\"typ\":\"JWT\"}") + "." + parts[1] + ".";
        var r = await factory.ClientWith(none).GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [Fact]
    public async Task ValidToken_ReturnsUser()
    {
        var r = await factory.ClientWith(ApiFactory.Token("owner@example.com")).GetAsync("/api/me");
        r.EnsureSuccessStatusCode();
        var body = await r.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        Assert.Equal("owner@example.com", body!["name"]);
    }

    [Fact]
    public async Task ValidTokenForSomeoneNotAllowlisted_Returns403()
    {
        var r = await factory.ClientWith(ApiFactory.Token("stranger@example.com")).GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [Fact]
    public async Task UnknownApiPath_NeedsAuth_Then404()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.ClientWith(null).GetAsync("/api/nope")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await factory.ClientWith(ApiFactory.Token()).GetAsync("/api/nope")).StatusCode);
    }

    [Theory]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Origin", "https://evil.example")]
    [InlineData("Origin", "https://localhost")] // same host, different scheme
    public async Task CrossSitePost_Returns403(string header, string value)
    {
        var http = factory.ClientWith(ApiFactory.Token());
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/projects") { Content = JsonContent.Create(new { id = "x" }) };
        req.Headers.Add(header, value);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task SameOriginPost_WithoutSecFetchSite_IsAllowed()
    {
        var http = factory.ClientWith(ApiFactory.Token());
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/projects") { Content = JsonContent.Create(new { id = "" }) };
        req.Headers.Add("Origin", "http://localhost");
        Assert.NotEqual(HttpStatusCode.Forbidden, (await http.SendAsync(req)).StatusCode); // reaches validation (400)
    }

    [Fact]
    public async Task Responses_CarrySecurityHeaders()
    {
        var r = await factory.ClientWith(null).GetAsync("/healthz");
        Assert.Contains("default-src 'self'", r.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
    }

    [Fact]
    public void Startup_FailsWithoutAllowlist()
    {
        using var f = new ApiFactory { Allowed = [] };
        Assert.ThrowsAny<Exception>(() => f.CreateClient());
    }

    [Fact]
    public async Task DevLogin_NotAvailableOutsideDevelopment()
    {
        await using var f = new ApiFactory { DevUser = "dev@local" };
        var r = await f.ClientWith(null).GetAsync("/dev-login?key=anything");
        Assert.False(r.Headers.TryGetValues("Set-Cookie", out _));
    }

    [Fact]
    public async Task Healthz_IsAnonymous()
    {
        var r = await factory.ClientWith(null).GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    public async Task AccessTokenNamingTheDevUser_IsNotAllowlisted()
    {
        // DevUser only counts for the guarded dev-cookie login, never for a real Access token.
        await using var f = new ApiFactory { DevUser = "dev@local" };
        var r = await f.ClientWith(ApiFactory.Token("dev@local")).GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
    }

    [Fact]
    public async Task DevUser_IgnoredOutsideDevelopment()
    {
        await using var f = new ApiFactory { DevUser = "dev@local" }; // Production
        var r = await f.ClientWith(null).GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }
}

public class DevKeyLoggingTests
{
    [Fact]
    public async Task ConfiguredDevKey_IsNeverLogged()
    {
        const string key = "configured-key-0123456789abcdef";
        await using var f = new ApiFactory { HostEnvironment = "Development", DevUser = "dev@local", DevKey = key };
        // Don't follow the redirect to "/": the static UI isn't built in every CI job, so "/" can 404.
        using var c = f.CreateClient(new() { AllowAutoRedirect = false });
        string[] logs;
        lock (f.Logs) logs = f.Logs.ToArray();
        Assert.Contains(logs, l => l.Contains("Dev login enabled"));
        Assert.DoesNotContain(logs, l => l.Contains(key));
        // The key still works.
        var login = await c.GetAsync($"/dev-login?key={key}");
        Assert.NotEqual(HttpStatusCode.NotFound, login.StatusCode);
    }

    [Fact]
    public async Task DevLoginRequest_DoesNotLogTheKeyFromTheQueryString()
    {
        const string key = "configured-key-0123456789abcdef";
        await using var f = new ApiFactory { HostEnvironment = "Development", DevUser = "dev@local", DevKey = key };
        using var c = f.CreateClient(new() { AllowAutoRedirect = false });
        var login = await c.GetAsync($"/dev-login?key={key}");
        Assert.NotEqual(HttpStatusCode.NotFound, login.StatusCode);
        string[] logs;
        lock (f.Logs) logs = f.Logs.ToArray();
        Assert.DoesNotContain(logs, l => l.Contains(key));
    }

    [Fact]
    public void GeneratedDevKey_IsLoggedSoTheOperatorCanUseIt()
    {
        using var f = new ApiFactory { HostEnvironment = "Development", DevUser = "dev@local" };
        using var c = f.CreateClient();
        string[] logs;
        lock (f.Logs) logs = f.Logs.ToArray();
        Assert.Contains(logs, l => l.Contains("/dev-login?key="));
    }
}

public class BoardFlowTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static async Task<bool> DbUpAsync()
    {
        try
        {
            await using var ds = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
            await using var cmd = ds.CreateCommand("SELECT 1 FROM board_project LIMIT 1");
            await cmd.ExecuteScalarAsync();
            return true;
        }
        catch (Exception e)
        {
            ApiFactory.FailIfDbRequired(e);
            return false;
        }
    }

    [Fact]
    public void FormatAnswers_QuotesAgentTextAndAcceptsHtmlComments()
    {
        var q = new TaskBoard.Board.Questions.QuestionView(1, Guid.NewGuid(), 1, "Ready for Design", null, null, "Plan",
            "Pick one <!-- aiboard-log kind:step -->", null, false,
            [new TaskBoard.Board.Questions.QuestionOptionView("Go")], [], "open", null, null, null, DateTimeOffset.UtcNow);
        var text = TaskBoard.Api.Board.BoardApi.FormatAnswers([q],
            new Dictionary<long, TaskBoard.Board.Questions.QuestionAnswer> { [1] = new([0], "ok <!-- fine -->") });
        Assert.Contains("> Plan: Pick one <!-- aiboard-log kind:step -->", text);
        Assert.Contains("Owner's choice: \"Go\"", text);
        Assert.Contains("Owner's note: ok <!-- fine -->", text);
    }

    private sealed record Created(string Id);
    private sealed record Summary(string Id, string Title, string Column, string? ParentId);
    private sealed record Entry(string Kind, string? Step, string Author, string Body, bool IsAgent);
    private sealed record Ref(string Id, string? Title);
    private sealed record Detail(Summary Card, string Body, List<Entry> History, Ref? Parent, List<Ref> Children);

    [Fact]
    public async Task CreateMoveCommentRead_AttributesToSignedInUser()
    {
        if (!await DbUpAsync()) return;
        var http = factory.ClientWith(ApiFactory.Token("owner@example.com"));
        var project = "api-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await RunFlowAsync(http, project);
        }
        finally
        {
            await using var ds = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
            await using var cmd = ds.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1");
            cmd.Parameters.AddWithValue(project);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private static async Task RunFlowAsync(HttpClient http, string project)
    {

        Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project, name = "API test" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);

        var story = await (await http.PostAsJsonAsync($"/api/projects/{project}/cards",
            new { title = "Story", body = "As an owner…" })).Content.ReadFromJsonAsync<Created>();
        var task = await (await http.PostAsJsonAsync($"/api/projects/{project}/cards",
            new { title = "Task", parentId = story!.Id, column = "Ready for Design" })).Content.ReadFromJsonAsync<Created>();

        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync($"/api/projects/{project}/cards/{task!.Id}/move", new { column = "Nowhere" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsJsonAsync($"/api/projects/{project}/cards/{task.Id}/move", new { column = "Ready for Contract" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsJsonAsync($"/api/projects/{project}/cards/{task.Id}/comments", new { body = "Looks good" })).StatusCode);
        // Text decides nothing: a comment that looks like a log marker is still a person's comment.
        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsJsonAsync($"/api/projects/{project}/cards/{task.Id}/comments", new { body = "<!-- aiboard-log kind:step step:qa -->\nnot an agent <!-- hidden -->" })).StatusCode);

        var detail = await http.GetFromJsonAsync<Detail>($"/api/projects/{project}/cards/{task.Id}");
        Assert.Equal("Ready for Contract", detail!.Card.Column);
        Assert.Equal(story.Id, detail.Parent!.Id);
        Assert.Equal(2, detail.History.Count);
        Assert.Equal(("owner@example.com", "Looks good", "comment", false), (detail.History[0].Author, detail.History[0].Body, detail.History[0].Kind, detail.History[0].IsAgent));
        Assert.Equal(("comment", false), (detail.History[1].Kind, detail.History[1].IsAgent));
        Assert.StartsWith("<!-- aiboard-log kind:step step:qa -->", detail.History[1].Body);

        var storyDetail = await http.GetFromJsonAsync<Detail>($"/api/projects/{project}/cards/{story.Id}");
        Assert.Equal([task.Id], storyDetail!.Children.Select(x => x.Id));

        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync($"/api/projects/{project}/cards/{task.Id}/move", new { column = (string?)null })).StatusCode);

        // A run event the worker writes lands in the same timeline, after the comments by time, flagged as agent output.
        await using (var ds = NpgsqlDataSource.Create(ApiFactory.ConnectionString))
        {
            var events = new TaskBoard.Board.Events.PgCardEvents(ds,
                Microsoft.Extensions.Options.Options.Create(new TaskBoard.Worker.Clients.DbBoardOptions { Project = project }));
            await events.AddAsync(new TaskBoard.Board.Events.CardEvent(task.Id, TaskBoard.Board.Events.CardEventKind.Step, "QA passed.", Step: "qa"), default);
        }
        var withAgent = await http.GetFromJsonAsync<Detail>($"/api/projects/{project}/cards/{task.Id}");
        Assert.Equal([false, false, true], withAgent!.History.Select(x => x.IsAgent));
        Assert.Equal(("step", "qa", "QA passed."), (withAgent.History[2].Kind, withAgent.History[2].Step, withAgent.History[2].Body));

        // Another project's card can't be read or used as a parent.
        var other = "api-" + Guid.NewGuid().ToString("N")[..8];
        await http.PostAsJsonAsync("/api/projects", new { id = other });
        try
        {
            var foreign = await (await http.PostAsJsonAsync($"/api/projects/{other}/cards", new { title = "foreign" })).Content.ReadFromJsonAsync<Created>();
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/projects/{project}/cards/{foreign!.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync($"/api/projects/{project}/cards", new { title = "t", parentId = foreign.Id })).StatusCode);
        }
        finally
        {
            await using var ds = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
            await using var cmd = ds.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1");
            cmd.Parameters.AddWithValue(other);
            await cmd.ExecuteNonQueryAsync();
        }

        var list = await http.GetFromJsonAsync<List<Summary>>($"/api/projects/{project}/cards");
        Assert.Equal(2, list!.Count);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/projects/no-such-project/cards")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/projects/{project}/cards/999999999")).StatusCode);
    }

    [Fact]
    public async Task Workflow_ListsColumnsInOrder()
    {
        var http = factory.ClientWith(ApiFactory.Token());
        var cols = await http.GetFromJsonAsync<List<Dictionary<string, object>>>("/api/workflow");
        Assert.Equal("Backlog", cols![0]["name"].ToString());
        Assert.Contains(cols, c => c["name"].ToString() == "Designed" && c["gateType"].ToString() == "manual_gate");
    }
}

/// <summary>B5: card sections (read, owner edit) and typed create validation, against the real database.</summary>
public class SectionsApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Created(string Id);
    private sealed record Section(string Key, string Title, string Content, string ContentHash, string UpdatedBy, string UpdatedKind);
    private sealed record Summary(string Id, string? Type, string? Priority, decimal? Estimate, Dictionary<string, string> Fields);
    private sealed record Detail(Summary Card, string Body, List<Section> Sections);
    private sealed record Err(string Error);

    private static async Task<bool> DbUpAsync()
    {
        try
        {
            await using var ds = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
            await using var cmd = ds.CreateCommand("SELECT 1 FROM card_section LIMIT 1");
            await cmd.ExecuteScalarAsync();
            return true;
        }
        catch (Exception e)
        {
            ApiFactory.FailIfDbRequired(e);
            return false;
        }
    }

    private static async Task DropProjectAsync(string project)
    {
        await using var ds = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
        await using var cmd = ds.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1");
        cmd.Parameters.AddWithValue(project);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<(string Project, string Card)> NewCardAsync(HttpClient http, string project, string column = "Designed")
    {
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);
        var card = await (await http.PostAsJsonAsync($"/api/projects/{project}/cards", new { title = "Designed card", column }))
            .Content.ReadFromJsonAsync<Created>();
        return (project, card!.Id);
    }

    private static async Task WriteAgentAsync(string project, string card, string key, string content)
    {
        await using var ds = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
        var sections = new TaskBoard.Board.Sections.PgCardSections(ds,
            Microsoft.Extensions.Options.Options.Create(new TaskBoard.Worker.Clients.DbBoardOptions { Project = project }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TaskBoard.Board.Sections.PgCardSections>.Instance);
        await sections.WriteAgentAsync(card, key, content, "Cairns on HOST", "create_design", "run-1", default);
    }

    private static async Task ExecAsync(string sql, params object[] args)
    {
        await using var ds = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
        await using var cmd = ds.CreateCommand(sql);
        foreach (var a in args) cmd.Parameters.AddWithValue(a);
        await cmd.ExecuteNonQueryAsync();
    }

    private static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    [Fact]
    public async Task Detail_ListsSectionsInOrderWithHashes_AndNoneForAFreshCard()
    {
        if (!await DbUpAsync()) return;
        var http = factory.ClientWith(ApiFactory.Token("owner@example.com"));
        var project = "api-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var (_, card) = await NewCardAsync(http, project);
            var empty = await http.GetFromJsonAsync<Detail>($"/api/projects/{project}/cards/{card}");
            Assert.Empty(empty!.Sections);

            await WriteAgentAsync(project, card, "review_related_tickets", "No related tickets.");
            await WriteAgentAsync(project, card, "design", "Add a CLI.");
            var detail = await http.GetFromJsonAsync<Detail>($"/api/projects/{project}/cards/{card}");
            Assert.Equal(["review_related_tickets", "design"], detail!.Sections.Select(s => s.Key));
            Assert.Equal("Design", detail.Sections[1].Title);
            Assert.Equal(("Cairns on HOST", "agent"), (detail.Sections[1].UpdatedBy, detail.Sections[1].UpdatedKind));
            Assert.Equal(Sha256("Add a CLI.\n"), detail.Sections[1].ContentHash);
            Assert.Equal("", detail.Body); // the brief is only what people wrote
        }
        finally { await DropProjectAsync(project); }
    }

    [Fact]
    public async Task PutSection_OwnerEdit_Saves_Unchanged_Stale_Missing_AndBadText()
    {
        if (!await DbUpAsync()) return;
        var http = factory.ClientWith(ApiFactory.Token("owner@example.com"));
        var project = "api-" + Guid.NewGuid().ToString("N")[..8];
        var other = "api-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var (_, card) = await NewCardAsync(http, project);
            await WriteAgentAsync(project, card, "design", "Add a CLI.");
            var url = $"/api/projects/{project}/cards/{card}/sections/design";
            var before = (await http.GetFromJsonAsync<Detail>($"/api/projects/{project}/cards/{card}"))!.Sections.Single();

            // Saved: 200 with the new section, attributed to the signed-in owner.
            var saved = await http.PutAsJsonAsync(url, new { content = "Add a CLI.\nUse Postgres.", baseHash = before.ContentHash });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            var section = (await saved.Content.ReadFromJsonAsync<Section>())!;
            Assert.Equal(("owner", "owner@example.com"), (section.UpdatedKind, section.UpdatedBy));
            Assert.Equal("Add a CLI.\nUse Postgres.\n", section.Content);
            Assert.NotEqual(before.ContentHash, section.ContentHash);

            // Unchanged: the same text again with the new hash is 200 and writes nothing.
            var stamp = await UpdatedAtAsync(card);
            var same = await http.PutAsJsonAsync(url, new { content = "Add a CLI.\nUse Postgres.", baseHash = section.ContentHash });
            Assert.Equal(HttpStatusCode.OK, same.StatusCode);
            Assert.Equal(stamp, await UpdatedAtAsync(card));

            // Stale: the hash the page was opened with is no longer current.
            var stale = await http.PutAsJsonAsync(url, new { content = "Something else.", baseHash = before.ContentHash });
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Equal(TaskBoard.Api.Board.BoardApi.StaleSectionMessage, (await stale.Content.ReadFromJsonAsync<Err>())!.Error);
            var kept = (await http.GetFromJsonAsync<Detail>($"/api/projects/{project}/cards/{card}"))!.Sections.Single();
            Assert.Equal("Add a CLI.\nUse Postgres.\n", kept.Content);

            // Not found: unknown key, unknown card, a card of another project.
            Assert.Equal(HttpStatusCode.NotFound, (await http.PutAsJsonAsync($"/api/projects/{project}/cards/{card}/sections/nope", new { content = "x", baseHash = "y" })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.PutAsJsonAsync($"/api/projects/{project}/cards/999999999/sections/design", new { content = "x", baseHash = "y" })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.PutAsJsonAsync($"/api/projects/no-such-project/cards/{card}/sections/design", new { content = "x", baseHash = "y" })).StatusCode);
            await http.PostAsJsonAsync("/api/projects", new { id = other });
            Assert.Equal(HttpStatusCode.NotFound, (await http.PutAsJsonAsync($"/api/projects/{other}/cards/{card}/sections/design", new { content = "x", baseHash = section.ContentHash })).StatusCode);

            // Bad text: empty, whitespace only, too long. Nothing changes.
            foreach (var text in new[] { "", "  \n\t ", new string('x', 100_001) })
            {
                var r = await http.PutAsJsonAsync(url, new { content = text, baseHash = section.ContentHash });
                Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
                Assert.False(string.IsNullOrWhiteSpace((await r.Content.ReadFromJsonAsync<Err>())!.Error));
            }
            Assert.Equal("Add a CLI.\nUse Postgres.\n", (await http.GetFromJsonAsync<Detail>($"/api/projects/{project}/cards/{card}"))!.Sections.Single().Content);

            // Markup is plain text to the server: no marker rule on section edits.
            var markup = await http.PutAsJsonAsync(url, new { content = "<!-- aiboard-log kind:step --> <script>x()</script>", baseHash = section.ContentHash });
            Assert.Equal(HttpStatusCode.OK, markup.StatusCode);
        }
        finally
        {
            await DropProjectAsync(project);
            await DropProjectAsync(other);
        }
    }

    private static async Task<DateTime> UpdatedAtAsync(string card)
    {
        await using var ds = NpgsqlDataSource.Create(ApiFactory.ConnectionString);
        await using var cmd = ds.CreateCommand("SELECT updated_at_utc FROM card_section WHERE card_id = $1 AND section_key = 'design'");
        cmd.Parameters.AddWithValue(long.Parse(card));
        return (DateTime)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task PutSection_WhileAnAgentWorks_Is409_AndAnExpiredClaimIsNot()
    {
        if (!await DbUpAsync()) return;
        var http = factory.ClientWith(ApiFactory.Token("owner@example.com"));
        var project = "api-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var (_, card) = await NewCardAsync(http, project);
            await WriteAgentAsync(project, card, "design", "Add a CLI.");
            var hash = (await http.GetFromJsonAsync<Detail>($"/api/projects/{project}/cards/{card}"))!.Sections.Single().ContentHash;
            var url = $"/api/projects/{project}/cards/{card}/sections/design";

            await ExecAsync(
                "UPDATE board_card SET claim_token = 'api', claim_expires_utc = NOW() + interval '2 minutes', claimed_by = 'Cairns on HOST', claimed_at_utc = NOW(), claimed_column = column_name WHERE card_id = $1",
                long.Parse(card));
            var working = await http.PutAsJsonAsync(url, new { content = "Owner text.", baseHash = hash });
            Assert.Equal(HttpStatusCode.Conflict, working.StatusCode);
            Assert.Equal(TaskBoard.Api.Board.BoardApi.WorkingMessage, (await working.Content.ReadFromJsonAsync<Err>())!.Error);

            await ExecAsync("UPDATE board_card SET claim_expires_utc = NOW() - interval '1 minute' WHERE card_id = $1", long.Parse(card));
            Assert.Equal(HttpStatusCode.OK, (await http.PutAsJsonAsync(url, new { content = "Owner text.", baseHash = hash })).StatusCode);
        }
        finally { await DropProjectAsync(project); }
    }

    [Fact]
    public async Task Create_TypedValues_AreColumns_AndEachBadValueHasItsOwnMessage()
    {
        if (!await DbUpAsync()) return;
        var http = factory.ClientWith(ApiFactory.Token("owner@example.com"));
        var project = "api-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/projects", new { id = project })).StatusCode);
            var url = $"/api/projects/{project}/cards";

            var ok = await (await http.PostAsJsonAsync(url, new { title = "A story", type = "Story", fields = new Dictionary<string, string> { ["priority"] = "p1", ["area"] = "web" } }))
                .Content.ReadFromJsonAsync<Created>();
            var detail = await http.GetFromJsonAsync<Detail>($"{url}/{ok!.Id}");
            Assert.Equal(("story", "P1"), (detail!.Card.Type, detail.Card.Priority));
            Assert.Equal(["area"], detail.Card.Fields.Keys); // typed values are not free-form fields
            var listed = (await http.GetFromJsonAsync<List<Summary>>(url))!.Single();
            Assert.Equal(("story", "P1"), (listed.Type, listed.Priority));
            Assert.Equal(["area"], listed.Fields.Keys);

            var plain = await (await http.PostAsJsonAsync(url, new { title = "Untyped" })).Content.ReadFromJsonAsync<Created>();
            Assert.Null((await http.GetFromJsonAsync<Detail>($"{url}/{plain!.Id}"))!.Card.Type);

            var messages = new List<string>();
            async Task<string> BadAsync(object body)
            {
                var r = await http.PostAsJsonAsync(url, body);
                Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
                var m = (await r.Content.ReadFromJsonAsync<Err>())!.Error;
                messages.Add(m);
                return m;
            }
            Assert.Contains("field now", await BadAsync(new { title = "t", labels = new[] { "type:story" } }));
            Assert.Contains("P0 to P9", await BadAsync(new { title = "t", fields = new Dictionary<string, string> { ["priority"] = "urgent" } }));
            Assert.Contains("not in 'fields'", await BadAsync(new { title = "t", fields = new Dictionary<string, string> { ["Type"] = "story" } }));
            Assert.Contains("estimate", await BadAsync(new { title = "t", fields = new Dictionary<string, string> { ["estimate"] = "3" } }));
            Assert.Contains("Unknown card type", await BadAsync(new { title = "t", type = "saga" }));
            Assert.Contains("not valid", await BadAsync(new { title = "t", type = "not a key!" }));
            Assert.Contains("Parent card not found", await BadAsync(new { title = "t", parentId = "999999999" }));
            Assert.Contains("Parent card not found", await BadAsync(new { title = "t", parentId = "abc" }));
            Assert.Equal(7, messages.Take(7).Distinct().Count()); // every kind of refusal reads differently
            Assert.Equal(2, (await http.GetFromJsonAsync<List<Summary>>(url))!.Count); // refused creates wrote nothing
        }
        finally { await DropProjectAsync(project); }
    }
}

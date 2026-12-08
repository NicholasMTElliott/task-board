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

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public const string Team = "test-team.cloudflareaccess.com";
    public const string Aud = "aud-1234";

    public static string ConnectionString =>
        Environment.GetEnvironmentVariable("TASKBOARD_TEST_PG_CONNECTION")
        ?? "Host=localhost;Port=5432;Database=aiboard;Username=aiboard;Password=aiboard;Include Error Detail=true";

    public string HostEnvironment { get; init; } = "Production";
    public string? DevUser { get; init; }
    public string[] Allowed { get; init; } = ["owner@example.com"];

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(HostEnvironment);
        builder.UseSetting("CloudflareAccess:TeamDomain", Team);
        builder.UseSetting("CloudflareAccess:Audience", Aud);
        if (DevUser is not null) builder.UseSetting("CloudflareAccess:DevUser", DevUser);
        for (var i = 0; i < Allowed.Length; i++) builder.UseSetting($"CloudflareAccess:AllowedEmails:{i}", Allowed[i]);
        builder.UseSetting("Database:ConnectionString", ConnectionString);
        builder.UseSetting("WorkflowConfigPath", Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../workflow.steps.json")));
        builder.ConfigureTestServices(s => s.AddSingleton<IAccessSigningKeys, TestKeys>());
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
        catch { return false; }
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
            new { title = "Story", body = "As an owner…", labels = new[] { "type:story" } })).Content.ReadFromJsonAsync<Created>();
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

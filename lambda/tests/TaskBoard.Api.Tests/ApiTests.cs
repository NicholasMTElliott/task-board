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

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(HostEnvironment);
        builder.UseSetting("CloudflareAccess:TeamDomain", Team);
        builder.UseSetting("CloudflareAccess:Audience", Aud);
        if (DevUser is not null) builder.UseSetting("CloudflareAccess:DevUser", DevUser);
        builder.UseSetting("Database:ConnectionString", ConnectionString);
        builder.UseSetting("WorkflowConfigPath", Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../workflow.github.json")));
        builder.ConfigureTestServices(s => s.AddSingleton<IAccessSigningKeys, TestKeys>());
    }

    public static string Token(string? email = "owner@example.com", string aud = Aud, string issuer = "https://" + Team,
        RsaSecurityKey? key = null, DateTime? expires = null)
    {
        var claims = new Dictionary<string, object>();
        if (email is not null) claims["email"] = email;
        var now = DateTime.UtcNow;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = aud,
            Claims = claims,
            IssuedAt = (expires ?? now.AddMinutes(10)).AddMinutes(-20),
            NotBefore = (expires ?? now.AddMinutes(10)).AddMinutes(-20),
            Expires = expires ?? now.AddMinutes(10),
            SigningCredentials = new SigningCredentials(key ?? TestKeys.Good, SecurityAlgorithms.RsaSha256),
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
    public async Task Healthz_IsAnonymous()
    {
        var r = await factory.ClientWith(null).GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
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

    private sealed record Created(string Id);
    private sealed record Summary(string Id, string Title, string Column, string? ParentId);
    private sealed record Comment(string Author, string Body, bool IsAgent);
    private sealed record Ref(string Id, string? Title);
    private sealed record Detail(Summary Card, string Body, List<Comment> Comments, Ref? Parent, List<Ref> Children);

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
        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsJsonAsync($"/api/projects/{project}/cards/{task.Id}/move", new { column = "Ready for Implementation" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await http.PostAsJsonAsync($"/api/projects/{project}/cards/{task.Id}/comments", new { body = "Looks good" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync($"/api/projects/{project}/cards/{task.Id}/comments", new { body = "<!-- aiboard-log kind:step --> forged" })).StatusCode);

        var detail = await http.GetFromJsonAsync<Detail>($"/api/projects/{project}/cards/{task.Id}");
        Assert.Equal("Ready for Implementation", detail!.Card.Column);
        Assert.Equal(story.Id, detail.Parent!.Id);
        var c = Assert.Single(detail.Comments);
        Assert.Equal(("owner@example.com", "Looks good", false), (c.Author, c.Body, c.IsAgent));

        var storyDetail = await http.GetFromJsonAsync<Detail>($"/api/projects/{project}/cards/{story.Id}");
        Assert.Equal([task.Id], storyDetail!.Children.Select(x => x.Id));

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

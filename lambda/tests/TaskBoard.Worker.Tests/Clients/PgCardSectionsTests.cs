using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Board.Claims;
using TaskBoard.Board.Sections;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>
/// Integration tests for <see cref="PgCardSections"/> against V36 <c>card_section</c>.
/// Returns early when the docker-compose Postgres is unreachable. Each test uses a fresh project slug.
/// </summary>
public class PgCardSectionsTests : IAsyncLifetime
{
    private readonly List<string> _projects = [];
    private NpgsqlDataSource? _ds;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_ds is null) return;
        foreach (var p in _projects)
        {
            await using var cmd = _ds.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1");
            cmd.Parameters.AddWithValue(p);
            await cmd.ExecuteNonQueryAsync();
        }
        await _ds.DisposeAsync();
    }

    private static string ConnectionString =>
        Environment.GetEnvironmentVariable("TASKBOARD_TEST_PG_CONNECTION")
        ?? "Host=localhost;Port=5432;Database=aiboard;Username=aiboard;Password=aiboard;Include Error Detail=true";

    private sealed record Ctx(DbTaskBoardClient Board, PgCardSections Sections, string Project, NpgsqlDataSource Db);

    private async Task<Ctx?> TryCreateAsync()
    {
        try
        {
            var ds = _ds ??= NpgsqlDataSource.Create(ConnectionString);
            await using (var cmd = ds.CreateCommand("SELECT 1 FROM card_section LIMIT 1"))
                await cmd.ExecuteScalarAsync();
            var project = "test-" + Guid.NewGuid().ToString("N")[..10];
            _projects.Add(project);
            var opts = Options.Create(new DbBoardOptions { Project = project });
            return new Ctx(new DbTaskBoardClient(ds, opts, NullLogger<DbTaskBoardClient>.Instance),
                new PgCardSections(ds, opts, NullLogger<PgCardSections>.Instance), project, ds);
        }
        catch (Exception e)
        {
            global::TaskBoard.Worker.Tests.Helpers.TestDb.FailIfRequired(e);
            return null;
        }
    }

    private static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private async Task ExecAsync(Ctx ctx, string sql, params object[] args)
    {
        await using var cmd = ctx.Db.CreateCommand(sql);
        foreach (var a in args) cmd.Parameters.AddWithValue(a);
        await cmd.ExecuteNonQueryAsync();
    }

    private static Task<CardSection?> WriteAsync(Ctx ctx, string card, string key, string content) =>
        ctx.Sections.WriteAgentAsync(card, key, content, "Cairns on HOST", "create_design", "run-1", CancellationToken.None);

    [Fact]
    public async Task WriteAgent_Upserts_KeepsPosition_AndHashIsSha256OfTheStoredText()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var card = await ctx.Board.CreateCardAsync(new CreateCardRequest("c", ""), ct);

        var first = await WriteAsync(ctx, card, "review_related_tickets", "No related tickets.\r\n");
        var design = await WriteAsync(ctx, card, "design", "Add a CLI.");
        Assert.Equal(0, first!.Position);
        Assert.Equal(1, design!.Position);
        Assert.Equal("No related tickets.\n", first.Content); // canonical form
        Assert.Equal(Sha256(design.Content), design.ContentHash);
        Assert.Equal("Design", design.Title);

        var again = await WriteAsync(ctx, card, "review_related_tickets", "Two related tickets.");
        Assert.Equal(0, again!.Position);
        Assert.NotEqual(first.ContentHash, again.ContentHash);
        Assert.Equal(["review_related_tickets", "design"], (await ctx.Sections.ListAsync(card, ct)).Select(s => s.Key));

        Assert.Null(await WriteAsync(ctx, card, "design", "  \n "));   // blank: skipped, existing text kept
        Assert.Equal("Add a CLI.\n", (await ctx.Sections.ListAsync(card, ct))[1].Content);
        await Assert.ThrowsAsync<ArgumentException>(() => WriteAsync(ctx, card, "Not A Key", "x"));
    }

    [Fact]
    public async Task WriteAgent_StripsNul_AndCutsOverlongTextWithANote()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var card = await ctx.Board.CreateCardAsync(new CreateCardRequest("c", ""), CancellationToken.None);

        var clean = await WriteAsync(ctx, card, "design", "a\0b");
        Assert.Equal("ab\n", clean!.Content);
        var cut = await WriteAsync(ctx, card, "optional:security", new string('x', SectionText.MaxLength + 500));
        Assert.True(cut!.Content.Length <= SectionText.MaxLength);
        Assert.EndsWith("…(truncated)\n", cut.Content);
    }

    [Fact]
    public async Task OwnerEdit_Saves_Unchanged_Stale_NotFound_AndBadText()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var card = await ctx.Board.CreateCardAsync(new CreateCardRequest("c", ""), ct);
        var written = await WriteAsync(ctx, card, "design", "Add a CLI.");

        var saved = await ctx.Sections.WriteOwnerAsync(card, "design", "Add a CLI.\nUse Postgres.", written!.ContentHash, "owner@example.com", ct);
        Assert.Equal(OwnerEdit.Saved, saved.Outcome);
        Assert.Equal(("owner", "owner@example.com", 0), (saved.Section!.UpdatedKind, saved.Section.UpdatedBy, saved.Section.Position));
        Assert.Equal(Sha256(saved.Section.Content), saved.Section.ContentHash);

        var same = await ctx.Sections.WriteOwnerAsync(card, "design", "Add a CLI.\nUse Postgres.", saved.Section.ContentHash, "owner@example.com", ct);
        Assert.Equal(OwnerEdit.Unchanged, same.Outcome);
        Assert.Equal(saved.Section.UpdatedAt, same.Section!.UpdatedAt);

        Assert.Equal(OwnerEdit.Stale, (await ctx.Sections.WriteOwnerAsync(card, "design", "Other.", written.ContentHash, "o", ct)).Outcome);
        Assert.Equal(OwnerEdit.NotFound, (await ctx.Sections.WriteOwnerAsync(card, "missing", "Other.", "x", "o", ct)).Outcome);
        Assert.Equal(OwnerEdit.NotFound, (await ctx.Sections.WriteOwnerAsync("999999999", "design", "Other.", "x", "o", ct)).Outcome);
        await Assert.ThrowsAsync<ArgumentException>(() => ctx.Sections.WriteOwnerAsync(card, "design", " \n", saved.Section.ContentHash, "o", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => ctx.Sections.WriteOwnerAsync(card, "design", new string('x', SectionText.MaxLength + 1), saved.Section.ContentHash, "o", ct));
        Assert.Equal("Add a CLI.\nUse Postgres.\n", (await ctx.Sections.ListAsync(card, ct)).Single().Content);

        // An agent writing later replaces the owner text and becomes the author again.
        var agent = await WriteAsync(ctx, card, "design", "Agent rewrite.");
        Assert.Equal("agent", agent!.UpdatedKind);
    }

    [Fact]
    public async Task OwnerEdit_IsRefusedWhileAWorkerRunsTheCard_ButNotForAnExpiredOrMovedClaim()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var card = await ctx.Board.CreateCardAsync(new CreateCardRequest("c", "", TargetColumn: "Designed"), ct);
        var hash = (await WriteAsync(ctx, card, "design", "Add a CLI."))!.ContentHash;
        var id = long.Parse(card);

        await ExecAsync(ctx, "UPDATE board_card SET claim_token = 't', claim_expires_utc = NOW() + interval '5 minutes', claimed_by = 'w', claimed_at_utc = NOW(), claimed_column = column_name WHERE card_id = $1", id);
        Assert.Equal(OwnerEdit.Working, (await ctx.Sections.WriteOwnerAsync(card, "design", "Owner.", hash, "o", ct)).Outcome);

        // Live token but no claimed column: not "working" (the rule is IS NOT TRUE), so the edit goes through.
        await ExecAsync(ctx, "UPDATE board_card SET claimed_column = NULL WHERE card_id = $1", id);
        var saved = await ctx.Sections.WriteOwnerAsync(card, "design", "Owner.", hash, "o", ct);
        Assert.Equal(OwnerEdit.Saved, saved.Outcome);

        // Expired lease.
        await ExecAsync(ctx, "UPDATE board_card SET claimed_column = column_name, claim_expires_utc = NOW() - interval '1 minute' WHERE card_id = $1", id);
        Assert.Equal(OwnerEdit.Saved, (await ctx.Sections.WriteOwnerAsync(card, "design", "Owner again.", saved.Section!.ContentHash, "o", ct)).Outcome);
    }

    [Fact]
    public async Task WriteAgent_BlockedOnTheCardRowDuringATakeover_IsRejectedAfterwards()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var card = await ctx.Board.CreateCardAsync(new CreateCardRequest("c", "", TargetColumn: "Designed"), ct);
        var id = long.Parse(card);
        await WriteAsync(ctx, card, "design", "Original.");
        await ExecAsync(ctx, "UPDATE board_card SET claim_token = 'old', claim_expires_utc = NOW() + interval '5 minutes', claimed_column = column_name WHERE card_id = $1", id);

        // Second connection: the takeover holds the card row lock while the stale worker's write starts.
        await using var conn = await ctx.Db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var takeover = new NpgsqlCommand("UPDATE board_card SET claim_token = 'new' WHERE card_id = $1", conn, tx))
        {
            takeover.Parameters.AddWithValue(id);
            await takeover.ExecuteNonQueryAsync(ct);
        }

        Task<CardSection?> stale;
        using (ClaimFence.Enter(id, "old"))
            stale = Task.Run(() => WriteAsync(ctx, card, "design", "Stale overwrite."));
        await Task.Delay(500);
        Assert.False(stale.IsCompleted, "the write must wait for the card row lock");

        await tx.CommitAsync(ct);
        await Assert.ThrowsAsync<ClaimLostException>(() => stale);
        Assert.Equal("Original.\n", (await ctx.Sections.ListAsync(card, ct)).Single().Content);
    }

    [Fact]
    public async Task OwnerEdit_BlockedBehindAConcurrentClaim_IsRefusedAsWorking()
    {
        var ctx = await TryCreateAsync();
        if (ctx is null) return;
        var ct = CancellationToken.None;
        var card = await ctx.Board.CreateCardAsync(new CreateCardRequest("c", "", TargetColumn: "Designed"), ct);
        var id = long.Parse(card);
        var hash = (await WriteAsync(ctx, card, "design", "Original."))!.ContentHash;

        await using var conn = await ctx.Db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var claim = new NpgsqlCommand("UPDATE board_card SET claim_token = 't', claim_expires_utc = NOW() + interval '5 minutes', claimed_by = 'w', claimed_at_utc = NOW(), claimed_column = column_name WHERE card_id = $1", conn, tx))
        {
            claim.Parameters.AddWithValue(id);
            await claim.ExecuteNonQueryAsync(ct);
        }

        var owner = Task.Run(() => ctx.Sections.WriteOwnerAsync(card, "design", "Owner.", hash, "o", ct));
        await Task.Delay(500);
        Assert.False(owner.IsCompleted, "the owner save must wait for the card row lock");

        await tx.CommitAsync(ct);
        Assert.Equal(OwnerEdit.Working, (await owner).Outcome);
        Assert.Equal("Original.\n", (await ctx.Sections.ListAsync(card, ct)).Single().Content);
    }

    [Fact]
    public async Task Sections_AreScopedToTheirProject_AndGoWithTheirCard()
    {
        var a = await TryCreateAsync();
        if (a is null) return;
        var b = (await TryCreateAsync())!;
        var ct = CancellationToken.None;
        var cardA = await a.Board.CreateCardAsync(new CreateCardRequest("a", ""), ct);
        var cardB = await b.Board.CreateCardAsync(new CreateCardRequest("b", ""), ct);
        var written = await WriteAsync(a, cardA, "design", "A's design.");
        await WriteAsync(b, cardB, "design", "B's design.");

        // Another project's client can neither read, write nor edit this card's sections.
        await Assert.ThrowsAsync<KeyNotFoundException>(() => b.Sections.ListAsync(cardA, ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => WriteAsync(b, cardA, "design", "intruder"));
        Assert.Equal(OwnerEdit.NotFound, (await b.Sections.WriteOwnerAsync(cardA, "design", "intruder", written!.ContentHash, "o", ct)).Outcome);
        Assert.Equal("A's design.\n", (await a.Sections.ListAsync(cardA, ct)).Single().Content);

        var many = await a.Sections.ListForCardsAsync([cardA, cardB], ct);
        Assert.Single(many[cardA]);
        Assert.Empty(many[cardB]); // the other project's card reads as having none

        // Deleting the card deletes its sections.
        await ExecAsync(a, "DELETE FROM board_card WHERE card_id = $1", long.Parse(cardA));
        await using var cmd = a.Db.CreateCommand("SELECT count(*) FROM card_section WHERE card_id = $1");
        cmd.Parameters.AddWithValue(long.Parse(cardA));
        Assert.Equal(0L, (long)(await cmd.ExecuteScalarAsync())!);
    }
}

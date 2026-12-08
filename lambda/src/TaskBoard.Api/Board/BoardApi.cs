using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Api.Board;

public sealed record ProjectDto(string Id, string Name);
public sealed record CreateProjectRequest(string Id, string? Name);
public sealed record CardSummaryDto(string Id, string Title, string Column, IReadOnlyList<string> Labels,
    IReadOnlyList<string> Assignees, IReadOnlyDictionary<string, string> Fields, string? ParentId,
    TaskBoard.Board.Steps.StepProgress? Steps = null,
    TaskBoard.Board.Questions.OpenQuestionSummary? Question = null,
    WorkingDto? Working = null);
/// <summary>A worker holds a live claim on the card and it is still in the column it claimed it in.</summary>
public sealed record WorkingDto(string By, DateTimeOffset Since, DateTimeOffset Until);
/// <summary>One line of a card's history. <c>Kind</c> is "comment" (a person) or a card-event kind (the worker).</summary>
public sealed record HistoryEntryDto(string Kind, string? Step, string Author, string Body, DateTimeOffset CreatedAt, bool IsAgent);
public sealed record CardRefDto(string Id, string? Title, string? Column = null);
public sealed record CardDetailDto(CardSummaryDto Card, string Body, IReadOnlyList<HistoryEntryDto> History,
    CardRefDto? Parent, IReadOnlyList<CardRefDto> Children, IReadOnlyList<CardRefDto> BlockedBy);
public sealed record CreateCardBody(string Title, string? Body, string? Column, string? ParentId,
    IReadOnlyList<string>? Labels, IReadOnlyDictionary<string, string>? Fields);
public sealed record MoveCardBody(string Column);
public sealed record CommentBody(string Body);

/// <summary>Minimal-API endpoints for the web board. All routes require an authenticated Access user.</summary>
public static partial class BoardApi
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$")]
    private static partial Regex ProjectSlug();

    public const string WorkingMessage = "An agent is working on this card. Wait for it to finish.";

    private static readonly HashSet<string> MetaKeys = new(StringComparer.OrdinalIgnoreCase) { "issueNumber", "parentCardId" };

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api");
        // An owner decision that would move a card a worker is running (CardEffect) is refused, not applied.
        api.AddEndpointFilter(async (ctx, next) =>
        {
            try { return await next(ctx); }
            catch (TaskBoard.Board.CardWorkingException) { return Results.Conflict(new { error = WorkingMessage }); }
        });

        api.MapGet("/me", (ClaimsPrincipal user) => Results.Ok(new { name = user.Identity!.Name }));

        api.MapGet("/workflow", (WorkflowColumns wf) => Results.Ok(wf.Columns));

        api.MapGet("/projects", async (NpgsqlDataSource db, CancellationToken ct) =>
        {
            await using var cmd = db.CreateCommand("SELECT project_id, name FROM board_project ORDER BY name");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var list = new List<ProjectDto>();
            while (await r.ReadAsync(ct)) list.Add(new ProjectDto(r.GetString(0), r.GetString(1)));
            return Results.Ok(list);
        });

        api.MapPost("/projects", async (CreateProjectRequest req, NpgsqlDataSource db, CancellationToken ct) =>
        {
            if (!ProjectSlug().IsMatch(req.Id ?? ""))
                return Results.BadRequest(new { error = "Project id must be lowercase letters, digits, and dashes." });
            await using var cmd = db.CreateCommand(
                "INSERT INTO board_project (project_id, name) VALUES ($1, $2) ON CONFLICT (project_id) DO NOTHING");
            cmd.Parameters.AddWithValue(req.Id!);
            cmd.Parameters.AddWithValue(string.IsNullOrWhiteSpace(req.Name) ? req.Id! : req.Name);
            return await cmd.ExecuteNonQueryAsync(ct) == 1
                ? Results.Created($"/api/projects/{req.Id}", new ProjectDto(req.Id!, req.Name ?? req.Id!))
                : Results.Conflict(new { error = $"Project '{req.Id}' already exists." });
        });

        var cards = api.MapGroup("/projects/{project}/cards");

        cards.MapGet("", async (string project, NpgsqlDataSource db, TaskBoard.Board.Steps.PgStepStore steps,
            TaskBoard.Board.Questions.PgQuestionStore questions, CancellationToken ct) =>
        {
            if (await RequireProjectAsync(db, project, ct) is { } bad) return bad;
            var board = Client(db, project, null);
            var all = await board.GetBoardCardsAsync(project, ct);
            var progress = await steps.GetProgressAsync(project, ct);
            var asked = await questions.GetOpenSummariesAsync(project, ct);
            return Results.Ok(all.Select(c => long.TryParse(c.Id, out var n)
                ? Summary(c) with { Steps = progress.GetValueOrDefault(n), Question = asked.GetValueOrDefault(n) }
                : Summary(c)));
        });

        cards.MapGet("/{id}", async (string project, string id, NpgsqlDataSource db, CancellationToken ct) =>
        {
            if (await RequireProjectAsync(db, project, ct) is { } bad) return bad;
            var board = Client(db, project, null);
            var deps = new DbCardDependencyClient(db, Opts(project, null));
            var refs = new DbCrossReferenceResolver(db, Opts(project, null));
            try
            {
                var card = await board.GetCardAsync(id, ct); // project-scoped; throws if not ours
                var history = await HistoryAsync(db, project, card.Id, ct);
                var structured = await refs.GetStructuredReferencesAsync(id, ct);
                var blockers = await deps.GetBlockersAsync(id, ct);
                var parent = structured.FirstOrDefault(r => r.ReferenceType == "parent_item");
                return Results.Ok(new CardDetailDto(
                    Summary(card), card.Body,
                    history,
                    parent is null ? null : new CardRefDto(parent.ReferencedCardId, parent.Title),
                    structured.Where(r => r.ReferenceType == "sub_item").Select(r => new CardRefDto(r.ReferencedCardId, r.Title)).ToList(),
                    blockers.Select(b => new CardRefDto(b.CardId, b.Title, b.ColumnId)).ToList()));
            }
            catch (Exception e) when (e is KeyNotFoundException or ArgumentException)
            {
                return Results.NotFound();
            }
        });

        cards.MapPost("", async (string project, CreateCardBody req, NpgsqlDataSource db, WorkflowColumns wf,
            ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (await RequireProjectAsync(db, project, ct) is { } bad) return bad;
            if (string.IsNullOrWhiteSpace(req?.Title)) return Results.BadRequest(new { error = "Title is required." });
            if (req.Column is not null && !wf.Contains(req.Column))
                return Results.BadRequest(new { error = $"Unknown column '{req.Column}'." });
            try
            {
                var id = await Client(db, project, user).CreateCardAsync(new CreateCardRequest(
                    req.Title.Trim(), req.Body ?? "", req.ParentId, null, req.Column, req.Labels, req.Fields), ct);
                return Results.Created($"/api/projects/{project}/cards/{id}", new { id });
            }
            catch (Exception e) when (e is KeyNotFoundException or ArgumentException)
            {
                return Results.BadRequest(new { error = "Parent card not found." });
            }
        });

        cards.MapPost("/{id}/move", async (string project, string id, MoveCardBody req, NpgsqlDataSource db,
            WorkflowColumns wf, CancellationToken ct) =>
        {
            if (await RequireProjectAsync(db, project, ct) is { } bad) return bad;
            if (!wf.Contains(req?.Column)) return Results.BadRequest(new { error = $"Unknown column '{req?.Column}'." });
            try
            {
                return await Client(db, project, null).MoveUnlessWorkingAsync(id, req!.Column, ct) switch
                {
                    TaskBoard.Board.MoveOutcome.Moved => Results.NoContent(),
                    TaskBoard.Board.MoveOutcome.Working => Results.Conflict(new { error = WorkingMessage }),
                    _ => Results.NotFound(),
                };
            }
            catch (Exception e) when (e is KeyNotFoundException or ArgumentException)
            {
                return Results.NotFound();
            }
        });

        MapSteps(api);
        MapQuestions(api);

        cards.MapPost("/{id}/comments", async (string project, string id, CommentBody req, NpgsqlDataSource db,
            ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (await RequireProjectAsync(db, project, ct) is { } bad) return bad;
            if (string.IsNullOrWhiteSpace(req?.Body)) return Results.BadRequest(new { error = "Comment is empty." });
            try
            {
                await Client(db, project, user).AddCommentAsync(id, req.Body, ct);
                return Results.NoContent();
            }
            catch (Exception e) when (e is KeyNotFoundException or ArgumentException)
            {
                return Results.NotFound();
            }
        });
    }

    private static IOptions<DbBoardOptions> Opts(string project, ClaimsPrincipal? user) =>
        Options.Create(new DbBoardOptions
        {
            Project = project,
            AgentUser = user?.Identity?.Name ?? "aiboard-agent",
        });

    /// <summary>
    /// One timeline: people's comments (<c>board_comment</c>) and the worker's run log (<c>card_event</c>).
    /// Which table a row came from decides <c>IsAgent</c>, never its text. Ties: events before comments, then id.
    /// <paramref name="cardId"/> must already be project-checked.
    /// </summary>
    private static async Task<List<HistoryEntryDto>> HistoryAsync(NpgsqlDataSource db, string project, string cardId, CancellationToken ct)
    {
        var rows = new List<(DateTimeOffset At, int Source, long Id, HistoryEntryDto Entry)>();
        await using (var cmd = db.CreateCommand(
            "SELECT comment_id, author, body, created_at_utc FROM board_comment WHERE card_id = $1"))
        {
            cmd.Parameters.AddWithValue(long.Parse(cardId));
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var at = new DateTimeOffset(r.GetDateTime(3), TimeSpan.Zero);
                rows.Add((at, 1, r.GetInt64(0), new HistoryEntryDto("comment", null, r.GetString(1), r.GetString(2), at, false)));
            }
        }
        var events = new TaskBoard.Board.Events.PgCardEvents(db, Opts(project, null));
        foreach (var e in await events.ListAsync(cardId, ct))
            rows.Add((e.CreatedAt, 0, e.Id, new HistoryEntryDto(e.Kind, e.Step, e.Author, e.Body, e.CreatedAt, true)));
        return rows.OrderBy(x => x.At).ThenBy(x => x.Source).ThenBy(x => x.Id).Select(x => x.Entry).ToList();
    }

    /// <summary>Per-request client: scoped to the route's project; writes are attributed to the signed-in user.</summary>
    private static DbTaskBoardClient Client(NpgsqlDataSource db, string project, ClaimsPrincipal? user) =>
        new(db, Opts(project, user), NullLogger<DbTaskBoardClient>.Instance);

    private static async Task<IResult?> RequireProjectAsync(NpgsqlDataSource db, string project, CancellationToken ct)
    {
        if (!ProjectSlug().IsMatch(project)) return Results.NotFound();
        await using var cmd = db.CreateCommand("SELECT 1 FROM board_project WHERE project_id = $1");
        cmd.Parameters.AddWithValue(project);
        return await cmd.ExecuteScalarAsync(ct) is null ? Results.NotFound() : null;
    }

    private static CardSummaryDto Summary(BoardCard c) => new(
        c.Id, c.Title, c.ColumnId, c.Labels ?? [], c.Assignees ?? [],
        (c.Metadata ?? new Dictionary<string, string>()).Where(kv => !MetaKeys.Contains(kv.Key)).ToDictionary(),
        c.Metadata?.GetValueOrDefault("parentCardId"),
        Working: c.Working is { } w ? new WorkingDto(w.By, w.Since, w.Until) : null);
}

using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Board.Quota;
using TaskBoard.Board.Sections;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Api.Board;

public sealed record ProjectDto(string Id, string Name);
public sealed record CreateProjectRequest(string Id, string? Name);
public sealed record CardSummaryDto(string Id, string Title, string Column, IReadOnlyList<string> Labels,
    IReadOnlyList<string> Assignees, IReadOnlyDictionary<string, string> Fields, string? ParentId,
    TaskBoard.Board.Steps.StepProgress? Steps = null,
    TaskBoard.Board.Questions.OpenQuestionSummary? Question = null,
    WorkingDto? Working = null,
    string? Type = null, string? Priority = null, decimal? Estimate = null,
    DateTimeOffset? WaitingSince = null, int Unblocks = 0,
    // P4-3: set while the card waits for a provider's quota (null otherwise).
    WaitDto? Wait = null);
/// <summary>A worker holds a live claim on the card and it is still in the column it claimed it in.</summary>
public sealed record WorkingDto(string By, DateTimeOffset Since, DateTimeOffset Until);
/// <summary>One line of a card's history. <c>Kind</c> is "comment" (a person) or a card-event kind (the worker).</summary>
/// <summary><c>EventId</c> is the <c>card_event</c> id (null for a comment); <c>State</c> and <c>Outcome</c> are what the worker recorded.</summary>
public sealed record HistoryEntryDto(string Kind, string? Step, string Author, string Body, DateTimeOffset CreatedAt, bool IsAgent,
    long? EventId = null, string? State = null, string? Outcome = null, bool Untrusted = false);
public sealed record CardRefDto(string Id, string? Title, string? Column = null);
/// <summary>
/// A prerequisite of the card. <c>Satisfied</c> uses the worker's rule (<c>DependencySatisfaction</c>) with the workflow's
/// satisfied columns. <c>Type</c> and <c>Working</c> let the page say what is available on it without the card list.
/// </summary>
public sealed record BlockerDto(string Id, string? Title, string? Column, bool Satisfied, string? Type, WorkingDto? Working);
/// <summary><c>Enforced</c>: the worker refuses to run a blocked card (policy enabled with enforced states). <c>HoldsAt</c>: those columns.</summary>
public sealed record DependencyGateDto(bool Enforced, IReadOnlyList<string> HoldsAt);
/// <summary>One agent-written (or owner-edited) section of a card. <c>ContentHash</c> is what an edit must send back as <c>baseHash</c>.</summary>
/// <summary><c>Untrusted</c>: outside content (a step marked untrusted wrote it, per the row or the workflow). Agents see it only if a step asks for it.</summary>
public sealed record SectionDto(string Key, string Title, string Content, string ContentHash, string UpdatedBy, string UpdatedKind, DateTimeOffset UpdatedAt, bool Untrusted = false);
public sealed record CardDetailDto(CardSummaryDto Card, string Body, IReadOnlyList<HistoryEntryDto> History,
    CardRefDto? Parent, IReadOnlyList<CardRefDto> Children, IReadOnlyList<BlockerDto> BlockedBy,
    IReadOnlyList<SectionDto> Sections, DecisionProofDto DecisionProof, MergeReceiptDto? Merge = null,
    DependencyGateDto? DependencyGate = null,
    WebToolsDto? WebTools = null);
/// <summary><c>Type</c> is a card type key. <c>Fields</c> holds free-form fields; <c>priority</c> may be set there, <c>type</c> and <c>estimate</c> may not.</summary>
public sealed record CreateCardBody(string Title, string? Body, string? Column, string? ParentId,
    IReadOnlyList<string>? Labels, IReadOnlyDictionary<string, string>? Fields, string? Type = null);
public sealed record EditSectionBody(string Content, string BaseHash);
public sealed record MoveCardBody(string Column);
/// <summary>An owner decision from the column they saw (<c>FromColumn</c>) to <c>To</c>, with an optional note posted as their comment.</summary>
/// <param name="FromColumnEnteredAt">When the card entered <c>FromColumn</c> as the owner saw it (the card's <c>waitingSince</c>, sent back unchanged). Old clients omit it and get the column-only check.</param>
public sealed record DecideBody(string FromColumn, string To, string? Note, DateTimeOffset? FromColumnEnteredAt = null);
public sealed record CommentBody(string Body);

/// <summary>Minimal-API endpoints for the web board. All routes require an authenticated Access user.</summary>
public static partial class BoardApi
{
    public const string WorkingMessage = "An agent is working on this card. Wait for it to finish.";
    public const string MovedMessage = "This card moved since you opened it. Its current decision is shown now.";
    public const string OpenQuestionsMessage = "This card has open questions. Answer them in the questions form.";
    public const string PlanChangedMessage = "The plan changed since you opened it. The new plan is shown now.";
    public const int MaxNoteLength = 4000;
    public const string StaleSectionMessage = "This section changed since you opened it. Reload to see the latest text.";

    private static readonly HashSet<string> TypedKeys = new(StringComparer.OrdinalIgnoreCase)
        { CardFields.Type, CardFields.Priority, CardFields.Estimate };

    private static readonly HashSet<string> MetaKeys = new(StringComparer.OrdinalIgnoreCase) { "issueNumber", "parentCardId" };

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api");
        TaskBoard.Api.Live.LiveApi.Map(api);
        WorkersApi.Map(api);
        // An owner decision that would move a card a worker is running (CardEffect) is refused, not applied.
        api.AddEndpointFilter(async (ctx, next) =>
        {
            try { return await next(ctx); }
            catch (TaskBoard.Board.CardWorkingException) { return Results.Conflict(new { error = WorkingMessage }); }
            catch (TaskBoard.Board.CardMovedException) { return Results.Conflict(new { error = MovedMessage }); }
            catch (TaskBoard.Board.OpenQuestionsException) { return Results.Conflict(new { error = OpenQuestionsMessage }); }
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
            if (!TaskBoard.Board.ProjectSlug.IsValid(req.Id ?? ""))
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

        cards.MapGet("", async (string project, NpgsqlDataSource db, WorkflowColumns wf, TaskBoard.Board.Steps.PgStepStore steps,
            TaskBoard.Board.Questions.PgQuestionStore questions, PgHarnessQuota quota, PgQuotaDecisions quotaDecisions,
            QuotaAccounts quotaAccounts, TaskBoard.Board.Claims.PgWorkers workers, IOptions<WorkersOptions> workerOptions, TaskBoard.Board.Resources.PgResourceReader resources,
            CancellationToken ct) =>
        {
            if (await RequireProjectAsync(db, project, ct) is { } bad) return bad;
            var board = Client(db, project, null);
            var all = await board.GetBoardCardsAsync(project, ct);
            var progress = await steps.GetProgressAsync(project, ct);
            var asked = await questions.GetOpenSummariesAsync(project, ct);
            // Open dependents of each card: not closed, not done (terminal or satisfied column), not in the backlog.
            var finished = wf.TerminalColumns.Concat(wf.SatisfiedColumns).Concat(wf.ManualEntryColumns).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unblocks = await new DbCardDependencyClient(db, Opts(project, null)).GetOpenDependentCountsAsync(finished, ct);
            var waits = await WaitsAsync(workers, workerOptions, resources, quota, quotaDecisions, quotaAccounts, wf, project, all, ct);
            return Results.Ok(all.Select(c => long.TryParse(c.Id, out var n)
                ? Summary(c) with
                {
                    Steps = progress.GetValueOrDefault(n), Question = asked.GetValueOrDefault(n),
                    Unblocks = unblocks.GetValueOrDefault(n), Wait = waits.GetValueOrDefault(c.Id),
                }
                : Summary(c)));
        });

        cards.MapGet("/{id}", async (string project, string id, NpgsqlDataSource db, WorkflowColumns wf,
            TaskBoard.Board.Questions.PgQuestionStore questions, TaskBoard.Board.Steps.PgStepStore stepStore,
            TaskBoard.Board.Artifacts.FileArtifactStore artifacts, PgHarnessQuota quota, PgQuotaDecisions quotaDecisions,
            QuotaAccounts quotaAccounts, TaskBoard.Board.Claims.PgWorkers workers, IOptions<WorkersOptions> workerOptions, TaskBoard.Board.Resources.PgResourceReader resources,
            CancellationToken ct) =>
        {
            if (await RequireProjectAsync(db, project, ct) is { } bad) return bad;
            var board = Client(db, project, null);
            var deps = new DbCardDependencyClient(db, Opts(project, null));
            var refs = new DbCrossReferenceResolver(db, Opts(project, null));
            try
            {
                var card = await board.GetCardAsync(id, ct); // project-scoped; throws if not ours
                var (history, events) = await HistoryAsync(db, project, card.Id, ct);
                var structured = await refs.GetStructuredReferencesAsync(id, ct);
                var blockers = await deps.GetBlockersAsync(id, ct);
                var sections = await Sections(db, project).ListAsync(card.Id, ct);
                var open = (await questions.GetOpenAsync(long.Parse(card.Id), ct, project)).Count > 0;
                var proof = DecisionProof.Resolve(wf, card.ColumnId, open, events,
                    sections.Select(s => s.Key).ToHashSet(StringComparer.OrdinalIgnoreCase));
                var blockerDtos = new List<BlockerDto>();
                foreach (var b in blockers)
                {
                    BoardCard? other = null;
                    try { other = await board.GetCardAsync(b.CardId, ct); } catch (KeyNotFoundException) { }
                    var shown = b with { ColumnId = other?.ColumnId ?? b.ColumnId, Title = b.Title ?? other?.Title };
                    blockerDtos.Add(new BlockerDto(b.CardId, shown.Title, shown.ColumnId,
                        DependencySatisfaction.IsSatisfied(shown, wf.SatisfiedColumns), other?.CardType,
                        other?.Working is { } w ? new WorkingDto(w.By, w.Since, w.Until) : null));
                }
                var merge = wf.TerminalColumns.Contains(card.ColumnId)
                    ? MergeReceiptView.Resolve(wf, card.ColumnId, events, await stepStore.GetMergeExpectationAsync(long.Parse(card.Id), ct, project))
                    : null;
                var parent = structured.FirstOrDefault(r => r.ReferenceType == "parent_item");
                var wait = (await WaitsAsync(workers, workerOptions, resources, quota, quotaDecisions, quotaAccounts, wf, project, [card], ct)).GetValueOrDefault(card.Id);
                return Results.Ok(new CardDetailDto(
                    Summary(card) with { Wait = wait }, card.Body,
                    history,
                    parent is null ? null : new CardRefDto(parent.ReferencedCardId, parent.Title),
                    structured.Where(r => r.ReferenceType == "sub_item").Select(r => new CardRefDto(r.ReferencedCardId, r.Title)).ToList(),
                    blockerDtos,
                    sections.Select(s => ToDto(s, wf)).ToList(), proof, merge,
                    new DependencyGateDto(wf.DependenciesEnforced, wf.DependencyHoldsAt),
                    await WebToolsAsync(db, artifacts, project, long.Parse(card.Id), ct)));
            }
            catch (Exception e) when (e is KeyNotFoundException or ArgumentException)
            {
                return Results.NotFound();
            }
        });

        MapWebTools(cards);
        MapQuota(cards);

        cards.MapPost("", async (string project, CreateCardBody req, NpgsqlDataSource db, WorkflowColumns wf,
            ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (await RequireProjectAsync(db, project, ct) is { } bad) return bad;
            if (string.IsNullOrWhiteSpace(req?.Title)) return Results.BadRequest(new { error = "Title is required." });
            if (req.Column is not null && !wf.Contains(req.Column))
                return Results.BadRequest(new { error = $"Unknown column '{req.Column}'." });
            if (ValidateCreate(req, wf) is { } invalid) return Results.BadRequest(new { error = invalid });
            string? type;
            try { type = string.IsNullOrWhiteSpace(req.Type) ? null : CardFields.ParseType(req.Type); }
            catch (ArgumentException e) { return Results.BadRequest(new { error = e.Message }); }
            try
            {
                var id = await Client(db, project, user).CreateCardAsync(new CreateCardRequest(
                    req.Title.Trim(), req.Body ?? "", req.ParentId, type, req.Column, req.Labels, req.Fields), ct);
                return Results.Created($"/api/projects/{project}/cards/{id}", new { id });
            }
            catch (KeyNotFoundException)
            {
                return Results.BadRequest(new { error = "Parent card not found." });
            }
            catch (ArgumentException e)
            {
                return Results.BadRequest(new { error = e.Message });
            }
        });

        cards.MapPut("/{id}/sections/{key}", async (string project, string id, string key, EditSectionBody req,
            NpgsqlDataSource db, WorkflowColumns wf, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (await RequireProjectAsync(db, project, ct) is { } bad) return bad;
            if (string.IsNullOrWhiteSpace(req?.Content)) return Results.BadRequest(new { error = "Section text can't be empty." });
            if (SectionText.Canonicalize(req.Content.Replace("\0", "")).Length > SectionText.MaxLength)
                return Results.BadRequest(new { error = $"Section text is too long. The most it can be is {SectionText.MaxLength} characters." });
            try
            {
                var result = await Sections(db, project).WriteOwnerAsync(id, key, req.Content, req.BaseHash ?? "",
                    user.Identity?.Name ?? "owner", ct);
                return result.Outcome switch
                {
                    OwnerEdit.Saved or OwnerEdit.Unchanged => Results.Ok(ToDto(result.Section!, wf)),
                    OwnerEdit.Working => Results.Conflict(new { error = WorkingMessage }),
                    OwnerEdit.Stale => Results.Conflict(new { error = StaleSectionMessage }),
                    _ => Results.NotFound(),
                };
            }
            catch (KeyNotFoundException)
            {
                return Results.NotFound();
            }
            catch (ArgumentException e)
            {
                return Results.BadRequest(new { error = e.Message });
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

        // Decisions that are a note and a move (approve, send back, accept as is, park): one transaction,
        // refused if the card moved since the owner opened it. "Move to…" stays on /move.
        cards.MapPost("/{id}/decide", async (string project, string id, DecideBody req, NpgsqlDataSource db,
            WorkflowColumns wf, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (await RequireProjectAsync(db, project, ct) is { } bad) return bad;
            if (string.IsNullOrWhiteSpace(req?.FromColumn)) return Results.BadRequest(new { error = "Say which column you were looking at." });
            if (!wf.Contains(req.To)) return Results.BadRequest(new { error = $"Unknown column '{req.To}'." });
            if (req.Note is { Length: > MaxNoteLength }) return Results.BadRequest(new { error = $"The note is longer than {MaxNoteLength} characters." });
            try
            {
                await Client(db, project, user).DecideAsync(id, req.FromColumn, req.To, req.Note, ct, req.FromColumnEnteredAt);
                return Results.NoContent();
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

    /// <summary>The first reason a create request is refused, or null. Each reason has its own plain message.</summary>
    private static string? ValidateCreate(CreateCardBody req, WorkflowColumns wf)
    {
        if (req.ParentId is not null && !long.TryParse(req.ParentId.TrimStart('#'), out _)) return "Parent card not found.";
        if (req.Labels?.Any(l => l.StartsWith("type:", StringComparison.OrdinalIgnoreCase)) == true)
            return "Card type is a field now: set 'type' instead of a 'type:' label.";
        if (req.Fields is { } fields)
        {
            if (fields.Keys.Any(k => k.Equals(CardFields.Type, StringComparison.OrdinalIgnoreCase)))
                return "Set the card type with 'type', not in 'fields'.";
            if (fields.Keys.Any(k => k.Equals(CardFields.Estimate, StringComparison.OrdinalIgnoreCase)))
                return "An estimate can't be set when a card is created. An agent estimates it.";
            foreach (var (k, v) in fields)
                if (k.Equals(CardFields.Priority, StringComparison.OrdinalIgnoreCase))
                    try { CardFields.ParsePriority(v); }
                    catch (ArgumentException e) { return e.Message; }
        }
        if (!string.IsNullOrWhiteSpace(req.Type))
        {
            string type;
            try { type = CardFields.ParseType(req.Type); }
            catch (ArgumentException e) { return e.Message; }
            if (wf.CardTypes.Count > 0 && !wf.CardTypes.Contains(type))
                return $"Unknown card type '{req.Type}'. Use one of: {string.Join(", ", wf.CardTypes)}.";
        }
        return null;
    }

    private static PgCardSections Sections(NpgsqlDataSource db, string project) =>
        new(db, Opts(project, null), NullLogger<PgCardSections>.Instance);

    private static SectionDto ToDto(CardSection s, WorkflowColumns workflow) =>
        new(s.Key, s.Title, s.Content, s.ContentHash, s.UpdatedBy, s.UpdatedKind, s.UpdatedAt,
            s.Untrusted || workflow.UntrustedSectionKeys.Contains(s.Key));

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
    private static async Task<(List<HistoryEntryDto> Entries, IReadOnlyList<TaskBoard.Board.Events.CardEventRecord> Events)> HistoryAsync(
        NpgsqlDataSource db, string project, string cardId, CancellationToken ct)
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
        var records = await events.ListAsync(cardId, ct);
        foreach (var e in records)
            // An event the API wrote for the signed-in owner (a quota decision) is theirs, not an agent's, but is not a comment:
            // a comment would change the rerun hash of every cached step (only board_comment feeds it).
            rows.Add((e.CreatedAt, 0, e.Id, new HistoryEntryDto(e.Kind, e.Step, e.Author, e.Body, e.CreatedAt,
                e.Data.GetValueOrDefault("by_owner") != "true", e.Id, e.State, e.Outcome, e.Untrusted)));
        return (rows.OrderBy(x => x.At).ThenBy(x => x.Source).ThenBy(x => x.Id).Select(x => x.Entry).ToList(), records);
    }

    /// <summary>Per-request client: scoped to the route's project; writes are attributed to the signed-in user.</summary>
    private static DbTaskBoardClient Client(NpgsqlDataSource db, string project, ClaimsPrincipal? user) =>
        new(db, Opts(project, user), NullLogger<DbTaskBoardClient>.Instance);

    private static async Task<IResult?> RequireProjectAsync(NpgsqlDataSource db, string project, CancellationToken ct)
    {
        if (!TaskBoard.Board.ProjectSlug.IsValid(project)) return Results.NotFound();
        await using var cmd = db.CreateCommand("SELECT 1 FROM board_project WHERE project_id = $1");
        cmd.Parameters.AddWithValue(project);
        return await cmd.ExecuteScalarAsync(ct) is null ? Results.NotFound() : null;
    }

    private static CardSummaryDto Summary(BoardCard c) => new(
        c.Id, c.Title, c.ColumnId, c.Labels ?? [], c.Assignees ?? [],
        (c.Metadata ?? new Dictionary<string, string>())
            .Where(kv => !MetaKeys.Contains(kv.Key) && !TypedKeys.Contains(kv.Key)).ToDictionary(),
        c.Metadata?.GetValueOrDefault("parentCardId"),
        Working: c.Working is { } w ? new WorkingDto(w.By, w.Since, w.Until) : null,
        Type: c.CardType, Priority: c.Priority, Estimate: c.Estimate, WaitingSince: c.ColumnEnteredAt);
}

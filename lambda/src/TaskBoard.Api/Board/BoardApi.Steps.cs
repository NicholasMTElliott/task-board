using System.Security.Claims;
using Npgsql;
using TaskBoard.Board;
using TaskBoard.Board.Artifacts;
using TaskBoard.Board.Steps;

namespace TaskBoard.Api.Board;

public sealed record StepsDto(string ApprovalMode, string? ContractStatus, IReadOnlyList<StepView> Steps);
public sealed record ApprovalModeBody(string Mode);
public sealed record NoteBody(string? Note);
public sealed record ApproveContractBody(IReadOnlyList<long>? StepIds);

/// <summary>
/// Phase 2 step endpoints: read a task's steps/attempts/evidence, decide on presented attempts
/// (accept / reject = CYCLE), set the approval mode, approve or reject the contract, fetch evidence files.
/// Decisions move the card back to the step-loop column so the worker continues; the worker owns
/// every other transition.
/// </summary>
public static partial class BoardApi
{
    /// <summary>Evidence types served inline. Anything else (svg, html, …) is served as text/plain.</summary>
    private static readonly HashSet<string> InlineTypes =
        ["image/png", "image/jpeg", "image/webp", "image/gif", "video/mp4", "video/webm"];

    private static void MapSteps(RouteGroupBuilder api)
    {
        var p = api.MapGroup("/projects/{project}");

        p.MapGet("/cards/{id}/steps", async (string project, string id, bool? includeStale, NpgsqlDataSource db,
            PgStepStore steps, CancellationToken ct) =>
        {
            if (await RequireCardAsync(db, project, id, ct) is not { } cardId) return Results.NotFound();
            return Results.Ok(new StepsDto(
                await steps.GetApprovalModeAsync(cardId, ct, project),
                await steps.GetContractStatusAsync(cardId, ct, project),
                await steps.GetStepsAsync(cardId, includeStale ?? false, ct, project)));
        });

        p.MapPost("/cards/{id}/approval-mode", async (string project, string id, ApprovalModeBody req,
            NpgsqlDataSource db, PgStepStore steps, CancellationToken ct) =>
        {
            if (await RequireCardAsync(db, project, id, ct) is not { } cardId) return Results.NotFound();
            if (!ApprovalModes.IsValid(req?.Mode)) return Results.BadRequest(new { error = "Mode must be checkpoints or every_step." });
            await steps.SetApprovalModeAsync(cardId, req!.Mode, ct);
            return Results.NoContent();
        });

        // Body is optional. With stepIds, the approval is refused if the plan the owner was shown is no longer the plan.
        p.MapPost("/cards/{id}/contract/approve", async (string project, string id, HttpRequest http, NpgsqlDataSource db,
            PgStepStore steps, WorkflowColumns wf, CancellationToken ct) =>
        {
            if (await RequireCardAsync(db, project, id, ct) is not { } cardId) return Results.NotFound();
            if (wf.StepLoopColumn is null) return Results.Problem("Workflow has no step_loop state.");
            ApproveContractBody? req = null;
            if (await HasRequestBodyAsync(http, ct))
            {
                if (!http.HasJsonContentType())
                    return Results.Json(new { error = "The body must be JSON like {\"stepIds\": [1, 2]}." }, statusCode: StatusCodes.Status415UnsupportedMediaType);
                try { req = await http.ReadFromJsonAsync<ApproveContractBody>(ct); }
                catch (System.Text.Json.JsonException) { return Results.BadRequest(new { error = "The body must be JSON like {\"stepIds\": [1, 2]}." }); }
            }
            try
            {
                if (!await steps.DecideContractAsync(cardId, approve: true, new CardEffect(MoveTo: wf.StepLoopColumn, Project: project), ct, req?.StepIds, project))
                    return Results.Conflict(new { error = "There is no proposed contract to approve." });
            }
            catch (TaskBoard.Board.PlanChangedException)
            {
                return Results.Conflict(new { error = PlanChangedMessage });
            }
            return Results.NoContent();
        });

        p.MapPost("/cards/{id}/contract/reject", async (string project, string id, NoteBody req, NpgsqlDataSource db,
            PgStepStore steps, WorkflowColumns wf, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (await RequireCardAsync(db, project, id, ct) is not { } cardId) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(req?.Note)) return Results.BadRequest(new { error = "Say what to change." });
            if (wf.ContractColumn is null) return Results.Problem("Workflow has no contract step.");
            var then = new CardEffect(MoveTo: wf.ContractColumn, Comment: "Contract change request: " + req.Note.Trim(),
                CommentAuthor: user.Identity!.Name, Project: project);
            if (!await steps.DecideContractAsync(cardId, approve: false, then, ct, project: project))
                return Results.Conflict(new { error = "There is no proposed contract to reject." });
            return Results.NoContent();
        });

        p.MapPost("/attempts/{attemptId:long}/accept", async (string project, long attemptId, NpgsqlDataSource db,
            PgStepStore steps, WorkflowColumns wf, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (await OwnedAttemptAsync(steps, project, attemptId, ct) is not { } owner) return Results.NotFound();
            if (!await steps.AcceptAsync(attemptId, user.Identity!.Name!, auto: false, ct, new CardEffect(MoveTo: wf.StepLoopColumn, RefuseOpenQuestions: true, Project: project)))
                return Results.Conflict(new { error = "This attempt is no longer waiting for a decision." });
            return Results.NoContent();
        });

        p.MapPost("/attempts/{attemptId:long}/reject", async (string project, long attemptId, NoteBody req,
            NpgsqlDataSource db, PgStepStore steps, WorkflowColumns wf, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (await OwnedAttemptAsync(steps, project, attemptId, ct) is not { } owner) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(req?.Note)) return Results.BadRequest(new { error = "Say what to change." });
            // The note is also a card comment: later agents (code review, fix steps) read comments, not
            // attempt rows, and must know the owner asked for this change.
            // Open questions have their own form (their answers reject the attempt); a stale page must not skip them.
            var then = new CardEffect(MoveTo: wf.StepLoopColumn, CommentAuthor: user.Identity!.Name, RefuseOpenQuestions: true, Project: project,
                Comment: $"Change request for step {owner.StepLabel} ({owner.StepTitle}): {req.Note.Trim()}");
            if (!await steps.RejectAsync(attemptId, user.Identity!.Name!, req.Note.Trim(), ct, then))
                return Results.Conflict(new { error = "This attempt is no longer waiting for a decision." });
            return Results.NoContent();
        });

        p.MapGet("/artifacts/{sha}", async (string project, string sha, PgStepStore steps,
            TaskBoard.Board.Questions.PgQuestionStore questions, FileArtifactStore store, HttpContext http, CancellationToken ct) =>
        {
            if (!TaskBoard.Board.ProjectSlug.IsValid(project) || !FileArtifactStore.IsSha256(sha)) return Results.NotFound();
            var type = await steps.GetArtifactContentTypeAsync(project, sha, ct)
                ?? await questions.GetEvidenceContentTypeAsync(project, sha, ct);
            if (type is null) return Results.NotFound(); // not evidence in this project
            var stream = store.OpenRead(sha);
            if (stream is null) return Results.NotFound();
            http.Response.Headers.CacheControl = "private, max-age=31536000, immutable"; // content-addressed
            return InlineTypes.Contains(type)
                ? Results.Stream(stream, type, enableRangeProcessing: true)
                : Results.Stream(stream, "text/plain; charset=utf-8");
        });
    }

    /// <summary>
    /// Whether the request carries a body. Asks the server (HTTP/2 and chunked bodies have no Content-Length);
    /// falls back to the headers where the server does not say.
    /// </summary>
    internal static async Task<bool> HasRequestBodyAsync(HttpRequest http, CancellationToken ct)
    {
        var possible = http.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>() is { } f
            ? f.CanHaveBody
            : http.ContentLength > 0 || http.Headers.TransferEncoding.Count > 0;
        if (!possible) return false;
        // HTTP/2 can say "a body may follow" and then end the stream with an empty DATA frame: that is no body.
        // Peek one byte (buffered, then rewound) so the JSON reader still sees everything.
        http.EnableBuffering();
        var one = new byte[1];
        var read = await http.Body.ReadAsync(one, ct);
        http.Body.Position = 0;
        return read > 0;
    }

    private static async Task<long?> RequireCardAsync(NpgsqlDataSource db, string project, string id, CancellationToken ct)
    {
        if (!TaskBoard.Board.ProjectSlug.IsValid(project) || !long.TryParse(id, out var cardId)) return null;
        await using var cmd = db.CreateCommand("SELECT 1 FROM board_card WHERE card_id = $1 AND project_id = $2");
        cmd.Parameters.AddWithValue(cardId);
        cmd.Parameters.AddWithValue(project);
        return await cmd.ExecuteScalarAsync(ct) is null ? null : cardId;
    }

    private static async Task<AttemptOwner?> OwnedAttemptAsync(PgStepStore steps, string project, long attemptId, CancellationToken ct)
    {
        var owner = await steps.GetAttemptOwnerAsync(attemptId, ct);
        return owner is not null && owner.ProjectId == project ? owner : null;
    }
}

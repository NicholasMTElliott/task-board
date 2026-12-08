using System.Security.Claims;
using System.Text;
using Npgsql;
using TaskBoard.Board;
using TaskBoard.Board.Questions;
using TaskBoard.Board.Steps;

namespace TaskBoard.Api.Board;

public sealed record AnswerItem(long QuestionId, IReadOnlyList<int>? Selected, string? Text);
public sealed record AnswersBody(IReadOnlyList<AnswerItem>? Answers);
public sealed record AnsweredDto(string? MovedTo);

/// <summary>
/// Structured owner questions: read the open ones, answer them all at once. Answers are posted to the
/// card as the owner's comment (so the next agent run reads them) and the card goes back to work:
/// for a step-loop question the failed attempt is rejected with the answers as its note; an
/// orchestrator-authored option may name its own column; otherwise the asking state's column.
/// </summary>
public static partial class BoardApi
{
    public const int MaxAnswerText = 4000;

    private static void MapQuestions(RouteGroupBuilder api)
    {
        var p = api.MapGroup("/projects/{project}/cards/{id}/questions");

        p.MapGet("", async (string project, string id, NpgsqlDataSource db, PgQuestionStore questions, CancellationToken ct) =>
        {
            if (await RequireCardAsync(db, project, id, ct) is not { } cardId) return Results.NotFound();
            return Results.Ok(await questions.GetOpenAsync(cardId, ct));
        });

        p.MapPost("/answers", async (string project, string id, AnswersBody req, NpgsqlDataSource db,
            PgQuestionStore questions, PgStepStore steps, WorkflowColumns wf, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (await RequireCardAsync(db, project, id, ct) is not { } cardId) return Results.NotFound();
            var open = await questions.GetOpenAsync(cardId, ct);
            if (open.Count == 0) return Results.Conflict(new { error = "There are no open questions on this card." });

            var given = (req?.Answers ?? []).GroupBy(a => a.QuestionId).ToDictionary(g => g.Key, g => g.First());
            if (!open.Select(q => q.Id).ToHashSet().SetEquals(given.Keys))
                return Results.Conflict(new { error = "The questions changed since you opened them. Reload and answer again." });

            var answers = new Dictionary<long, QuestionAnswer>();
            foreach (var q in open)
            {
                var a = given[q.Id];
                var selected = (a.Selected ?? []).Distinct().ToList();
                var text = a.Text?.Trim();
                var name = q.Header ?? $"question {q.Seq}";
                if (selected.Any(i => i < 0 || i >= q.Options.Count))
                    return Results.BadRequest(new { error = $"Unknown option for {name}." });
                if (!q.MultiSelect && selected.Count > 1)
                    return Results.BadRequest(new { error = $"Pick one option for {name}." });
                if (selected.Count == 0 && string.IsNullOrEmpty(text))
                    return Results.BadRequest(new { error = $"Answer {name}: pick an option or type your own answer." });
                if (text is { Length: > MaxAnswerText })
                    return Results.BadRequest(new { error = $"Your answer to {name} is over {MaxAnswerText} characters." });
                if (text?.Contains(AgentMarker) == true)
                    return Results.BadRequest(new { error = "Answers may not contain agent log markers." });
                answers[q.Id] = new QuestionAnswer(selected, string.IsNullOrEmpty(text) ? null : text);
            }

            var by = user.Identity!.Name!;
            var note = FormatAnswers(open, answers);

            // Where the card goes next: a step-loop question rejects the failed attempt (the answers are
            // its change request) and resumes the loop; otherwise an orchestrator option's column, or the
            // asking state's column. All of it commits with the answers or not at all.
            var attemptId = open.Select(q => q.AttemptId).FirstOrDefault(a => a is not null);
            string? target;
            if (attemptId is not null)
                target = wf.StepLoopColumn ?? open[0].ReturnColumn;
            else
                target = open.Select(q => answers[q.Id].Selected.Count == 1 ? q.Options[answers[q.Id].Selected[0]].MoveTo : null)
                    .FirstOrDefault(m => m is not null) ?? open[0].ReturnColumn;
            if (target is not null && !wf.Contains(target)) target = null;

            var then = new CardEffect(MoveTo: target, Comment: note, CommentAuthor: by);
            if (!await questions.AnswerAllAsync(cardId, answers, by, ct, then, attemptId, note))
                return Results.Conflict(new { error = "The questions changed since you opened them. Reload and answer again." });
            return Results.Ok(new AnsweredDto(target));
        });
    }

    /// <summary>
    /// The owner's answers as plain text for the card history and the agent's next prompt. Question and
    /// option text was written by the agent, so it is quoted ("> " lines, quoted labels) and its log
    /// markers are neutralised; only the "Owner's …" lines are the owner's own words.
    /// </summary>
    internal static string FormatAnswers(IReadOnlyList<QuestionView> open, IReadOnlyDictionary<long, QuestionAnswer> answers)
    {
        var sb = new StringBuilder("Answers to the agent's questions. Lines starting with \">\" and quoted option names are the agent's words; the owner's own words follow \"Owner's\".\n");
        foreach (var q in open)
        {
            var a = answers[q.Id];
            sb.Append('\n').Append(QuoteBlock(q.Header is null ? q.Question : $"{q.Header}: {q.Question}")).Append('\n');
            var picked = a.Selected.Select(i => "\"" + OneLine(q.Options[i].Label) + "\"").ToList();
            if (picked.Count > 0) sb.Append("Owner's choice: ").Append(string.Join("; ", picked)).Append('\n');
            if (a.Text is not null) sb.Append(picked.Count > 0 ? "Owner's note: " : "Owner's answer: ").Append(a.Text).Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    private static string Neutralise(string agentText) => agentText.Replace(AgentMarker, "aiboard_log", StringComparison.OrdinalIgnoreCase);

    private static string QuoteBlock(string agentText) =>
        string.Join("\n", Neutralise(agentText).Replace("\r", "").Split('\n').Select(l => "> " + l));

    private static string OneLine(string agentText) =>
        Neutralise(agentText).Replace("\r", " ").Replace("\n", " ").Replace("\"", "'").Trim();
}

using TaskBoard.Board.Artifacts;
using TaskBoard.Board.Questions;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Processing.Steps;

/// <summary>
/// Stores an agent's NEEDS_INFO questions as structured owner questions (DB board), copying any
/// evidence files the agent named into the artifact store. Agent text is untrusted: sizes and counts
/// are capped, evidence paths are validated like step evidence, and options can never carry a
/// card transition (only orchestrator-authored options may).
/// </summary>
public sealed class QuestionRecorder(PgQuestionStore questions, FileArtifactStore artifacts, ILogger<QuestionRecorder> logger)
{
    public const int MaxQuestions = 4;
    public const int MaxOptions = 6;
    public const int MaxEvidencePerQuestion = 6;

    /// <summary>
    /// Records the questions. Returns false (and records nothing) when there are none.
    /// <paramref name="trustedOptions"/> marks orchestrator-authored questions whose options may carry MoveTo.
    /// </summary>
    public async Task<bool> RecordAsync(long cardId, string askedIn, string? returnColumn, long? attemptId,
        IReadOnlyList<AgentQuestion>? asked, string? worktreePath, CancellationToken ct, bool trustedOptions = false)
    {
        var list = (asked ?? []).Where(q => !string.IsNullOrWhiteSpace(q.Question)).Take(MaxQuestions).ToList();
        if (list.Count == 0) return false;

        var stored = new List<NewQuestion>();
        foreach (var q in list)
        {
            var options = q.EffectiveOptions.Take(MaxOptions).Select(o => new QuestionOptionView(
                StepFiles.Clip(o.Label.Trim(), 120),
                Clip(o.Description, 500),
                o.Pros?.Take(6).Select(p => StepFiles.Clip(p, 200)).ToList(),
                o.Cons?.Take(6).Select(c => StepFiles.Clip(c, 200)).ToList(),
                Clip(o.Ramifications, 500),
                o.Recommended,
                trustedOptions ? o.MoveTo : null)).ToList();

            // At most one recommendation, and it leads (bottom line first).
            var firstRec = options.FindIndex(o => o.Recommended);
            options = options.Select((o, i) => o with { Recommended = i == firstRec }).ToList();
            if (firstRec > 0) options = [options[firstRec], .. options.Where((_, i) => i != firstRec)];

            var evidence = new List<QuestionEvidenceView>();
            foreach (var e in (q.Evidence ?? []).Take(MaxEvidencePerQuestion))
            {
                if (worktreePath is null) break;
                var (item, problem) = StepFiles.ResolveEvidence(worktreePath, e.File, e.Caption);
                if (item is null)
                {
                    logger.LogWarning("Question evidence skipped on card {CardId}: {Problem}", cardId, problem);
                    continue;
                }
                var (sha, bytes) = await artifacts.PutFileAsync(item.FullPath, ct);
                evidence.Add(new QuestionEvidenceView(sha, item.ContentType, item.Kind, item.Caption, bytes));
            }

            stored.Add(new NewQuestion(
                StepFiles.Clip(q.Question.Trim(), 500),
                Clip(q.Header, 40),
                Clip(q.Context, 2000),
                q.MultiSelect && options.Count > 1,
                options,
                evidence));
        }

        await questions.AskAsync(cardId, askedIn, returnColumn, attemptId, stored, ct);
        logger.LogInformation("Recorded {Count} owner question(s) on card {CardId} from {AskedIn}", stored.Count, cardId, askedIn);
        return true;
    }

    private static string? Clip(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : StepFiles.Clip(s.Trim(), max);
}

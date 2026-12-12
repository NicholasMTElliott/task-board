namespace TaskBoard.Board.Events;

/// <summary>Kinds of run-log events. The table CHECK constraint mirrors this list; a new kind needs a migration.</summary>
public static class CardEventKind
{
    public const string Run = "run";
    public const string Step = "step";
    public const string CacheHit = "cache_hit";
    public const string Gate = "gate";
    public const string Optional = "optional";
    public const string Candidate = "candidate";
    public const string StepLoop = "step_loop";
    public const string ShutdownNotice = "shutdown_notice";
    public const string RateLimitNotice = "rate_limit_notice";
    public const string DependencyBlocked = "dependency_blocked";
    public const string CompletionProgress = "completion_progress";
    public const string CrossCardNotification = "cross_card_notification";
    public const string CreatedTicketDedupe = "created_ticket_dedupe";
    /// <summary>V42: the web tool calls of one run (a summary; the rows are in tool_call). Always untrusted: it holds URLs and queries an agent chose.</summary>
    public const string Tool = "tool";
}

/// <summary>
/// One thing the worker did on a card (step output, gate verdict, notice...). <see cref="Body"/> is markdown with no marker line.
/// A non-null <see cref="ReplaceKey"/> replaces the earlier event with the same key on the same card and moves it to the bottom.
/// </summary>
/// <remarks>
/// <c>Data["final"] = "true"</c> marks a terminal replace-keyed event. A later event with the same key that is not final
/// does not replace it (a slow worker's stale progress cannot overwrite the final completion). See <see cref="CardEventData.FinalKey"/>.
/// </remarks>
public sealed record CardEvent(
    string CardId,
    string Kind,
    string Body,
    string? State = null,
    string? Step = null,
    string? RunId = null,
    string? Outcome = null,
    int? Attempt = null,
    string? ReplaceKey = null,
    IReadOnlyDictionary<string, string>? Data = null,
    // V41: written during an untrusted step's run; never shown to a later agent (Agent History).
    bool Untrusted = false);

public sealed record CardEventRecord(
    long Id,
    string Kind,
    string? State,
    string? Step,
    string? RunId,
    string? Outcome,
    int? Attempt,
    string Author,
    string Body,
    IReadOnlyDictionary<string, string> Data,
    DateTimeOffset CreatedAt,
    string? ReplaceKey = null,
    bool Untrusted = false);

/// <summary>Well-known <see cref="CardEvent.Data"/> keys.</summary>
public static class CardEventData
{
    /// <summary>Data key marking a terminal replace-keyed event; value <see cref="True"/>.</summary>
    public const string FinalKey = "final";
    public const string True = "true";

    public static IReadOnlyDictionary<string, string> Final { get; } =
        new Dictionary<string, string> { [FinalKey] = True };
}

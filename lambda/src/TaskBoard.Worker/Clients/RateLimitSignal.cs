namespace TaskBoard.Worker.Clients;

/// <summary>
/// A usage-window limit the CLI reported (P4-3): the family (<c>claude</c>, <c>codex</c>), when the window
/// resets if the CLI said, and the kind of window. Only a rejected <c>rate_limit_event</c> or usage-limit
/// text produces one; "overloaded", a plain 429 and gateway errors never do. The account is not here: the
/// quota decorator adds the configured account label.
/// </summary>
public sealed record RateLimitSignal(
    string Family,
    DateTimeOffset? ResetsAt = null,
    string? LimitType = null,
    string Source = "event",
    // The one event line that matched, redacted and cut, so the first real occurrence can become a fixture.
    string? Evidence = null);

/// <summary>What <see cref="AgentOutputParser.ParseRateLimit"/> found in a rejected <c>rate_limit_event</c>.</summary>
public sealed record ParsedRateLimit(string Status, DateTimeOffset? ResetsAt, string? LimitType, string Line);

namespace TaskBoard.Worker.Clients;

/// <summary>
/// Thrown when the Claude setup-token file cannot be used at run time (missing after being
/// present at startup, unreadable, or not in the strict format). The message names the file
/// path and the rule that was broken, never any file content.
/// </summary>
/// <remarks>
/// Handled like <see cref="RateLimitException"/>: the card stays in its column, the claim is
/// released and the poller backs off. It never sends a card to Error, and it never triggers
/// role fallback (a fallback provider cannot fix the owner's token file).
/// </remarks>
public sealed class ClaudeTokenUnavailableException(string message) : AgentEnvironmentUnavailableException(message);

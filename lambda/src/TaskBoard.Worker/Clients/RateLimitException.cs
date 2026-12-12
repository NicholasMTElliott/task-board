namespace TaskBoard.Worker.Clients;

/// <summary>
/// Identifies the subsystem that triggered the rate limit.
/// </summary>
public enum RateLimitSource
{
    /// <summary>Agent CLI subprocess (Claude, Codex).</summary>
    AgentCli
}

/// <summary>
/// Thrown when an API call or CLI invocation is rejected due to rate limiting.
/// <see cref="Processing.PollingRunner"/> uses this to defer the card. A <see cref="Signal"/> means a usage
/// window is out (P4-3): the quota decorator records it and the card is held until it clears. No signal
/// ("overloaded", a plain 429) means a short per-card defer.
/// </summary>
public sealed class RateLimitException(
    string message,
    RateLimitSource source = RateLimitSource.AgentCli,
    DateTimeOffset? resetAt = null,
    RateLimitSignal? signal = null) : InvalidOperationException(message)
{
    /// <summary>Which subsystem hit the rate limit.</summary>
    public new RateLimitSource Source { get; } = source;

    /// <summary>When the rate-limit window resets, if the CLI reported it.</summary>
    public DateTimeOffset? ResetAt { get; } = resetAt ?? signal?.ResetsAt;

    /// <summary>The usage-window limit behind this exception, or null (no quota state to record).</summary>
    public RateLimitSignal? Signal { get; } = signal;

    /// <summary>
    /// True when this exception was built from failed slots whose own executor calls were already
    /// recorded by the quota decorator (the slot chain throws a fresh exception that has no signal).
    /// </summary>
    public bool AlreadyRecorded { get; init; }
}

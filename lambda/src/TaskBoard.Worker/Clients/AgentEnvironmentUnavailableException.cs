namespace TaskBoard.Worker.Clients;

/// <summary>
/// The run cannot start because something the OWNER controls is unusable (the Claude token file, the egress
/// proxy). Handled like <see cref="RateLimitException"/>: the card stays in its column, the claim is released, the
/// run is recorded INFRASTRUCTURE and the poller backs off. It never sends a card to Error and never triggers role
/// fallback (another provider cannot fix the owner's environment). The message names the fix, never a secret.
/// </summary>
public abstract class AgentEnvironmentUnavailableException(string message) : InvalidOperationException(message);

namespace TaskBoard.Worker.Clients;

/// <summary>
/// A run's FIRST resource lease could not be taken in <c>Resources:WaitSeconds</c> (P4-4, H2): the Claude or Codex cap is full, the
/// local model or the GPU is in use. The card stays in its column and the claim is released, like any
/// <see cref="AgentEnvironmentUnavailableException"/>, but the poller does NOT sleep or count an error for it: it defers that card
/// only and goes on with the others. A step-loop attempt is requeued. Never an Error transition, never a role fallback.
/// </summary>
public sealed class ResourceBusyException(string message, string resource) : AgentEnvironmentUnavailableException(message)
{
    /// <summary>The resource that was full.</summary>
    public string Resource { get; } = resource;
}

/// <summary>
/// A lease the call held could not be renewed in time, or was taken away (the database says it ran out). The call is cancelled so
/// the executor stops and removes its container; the card stays in its column and the poller backs off like for any
/// environment problem.
/// </summary>
public sealed class ResourceLeaseLostException(string message) : AgentEnvironmentUnavailableException(message);

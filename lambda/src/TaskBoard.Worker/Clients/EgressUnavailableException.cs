namespace TaskBoard.Worker.Clients;

/// <summary>
/// Thrown before an agent container starts when the isolation it relies on is not in place: the internal
/// <c>aiboard-agents</c> network is missing or not internal, or the egress proxy is not running or not attached
/// (to <c>aiboard-agents</c>; to <c>llm-net</c> for local Qwen). The message names the command that fixes it.
/// </summary>
public sealed class EgressUnavailableException(string message) : AgentEnvironmentUnavailableException(message);

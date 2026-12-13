namespace TaskBoard.Worker.Processing;

/// <summary>How a direct <c>--mode agent --card-id N</c> run maps its result to the command's exit code.</summary>
public static class DirectRunOutcome
{
    /// <summary>
    /// True when nothing ran because quota changed and this worker can run no fallback (<see cref="AgentRunResult.Held"/>): the
    /// command prints <paramref name="reason"/> and exits 1. Polling treats the same result as a deferred card instead.
    /// </summary>
    public static bool NotRun(AgentRunResult result, out string reason)
    {
        reason = result.Held ? result.ErrorDetail ?? QuotaRunPlan.HeldMessage : "";
        return result.Held;
    }

    /// <summary>The exit code for a result that did not run (1), or null when the result is an ordinary one (the caller's default applies).</summary>
    public static int? ExitCode(AgentRunResult result) => result.Held ? 1 : null;
}

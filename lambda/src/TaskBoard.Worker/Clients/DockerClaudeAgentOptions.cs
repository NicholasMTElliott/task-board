namespace TaskBoard.Worker.Clients;

/// <summary>
/// Configuration for running the Claude CLI inside a Docker container
/// (see <see cref="DockerClaudeAgentExecutor"/>).
/// </summary>
/// <remarks>
/// Bound from the <c>DockerAgents:Claude</c> configuration section. The legacy
/// <c>Docker</c> section is still honoured as a fallback; a deprecation warning
/// is emitted when that section is the only one populated.
/// </remarks>
public sealed class DockerClaudeAgentOptions : DockerAgentOptionsBase
{
    /// <summary>New-style configuration section.</summary>
    public const string SectionName = "DockerAgents:Claude";

    /// <summary>Legacy configuration section. Deprecated; retained for backward compatibility.</summary>
    public const string LegacySectionName = "Docker";

    public DockerClaudeAgentOptions()
    {
        // Default image is the aiboard-agent-sandbox (node:24-bookworm-slim + Claude CLI).
        ImageName = "aiboard-agent-sandbox:latest";
    }

    /// <summary>
    /// Mount point inside the container for host-side system prompt files (read-only).
    /// The parent directory of <c>SystemPromptFilePath</c> is mounted here.
    /// </summary>
    public string PromptMountPoint { get; set; } = "/mnt/aiboard/prompts";

    /// <summary>Maximum Claude CLI budget per container invocation.</summary>
    public decimal MaxBudgetUsd { get; set; } = 10.00m;

    // No credential options: since P3-b (D24) the container never holds a Claude login or the real token.
    // CredentialPath, CredentialMountPoint and TokenFile were removed; StartupConfigValidator names the replacement.

    /// <summary>
    /// Directory for the per-run secret staging folders (env file with the run token). Null (default) =
    /// <c>%LOCALAPPDATA%/aiboard/run-secrets</c>. Tests set a private temp directory.
    /// </summary>
    public string? RunSecretsRoot { get; set; }
}

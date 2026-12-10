using Npgsql;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Models;

public static class PrerequisiteValidator
{
    /// <summary>
    /// Probes the local system for what can run agents. Agents run only in Docker (P3-1b), so the
    /// result is <c>{"docker"}</c> when the Docker CLI and daemon answer, else empty.
    /// Safe to call before host build (no DI dependencies).
    /// </summary>
    public static async Task<HashSet<string>> DetectAvailableProvidersAsync(
        CancellationToken cancellationToken = default)
    {
        var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (await IsDockerAvailableAsync(cancellationToken))
            available.Add("docker");

        return available;
    }

    /// <summary>
    /// Validates that all runtime prerequisites are met for the configured
    /// providers and board. Returns a list of human-readable error messages
    /// (empty = all checks passed).
    /// </summary>
    public static async Task<List<string>> ValidateAsync(
        WorkflowConfig config,
        HashSet<string> availableProviders,
        string promptBaseDirectory,
        CancellationToken cancellationToken = default)
    {
        var errors = new List<string>();

        // Git is always required (worktree operations)
        await ValidateCliToolAsync(errors, "git", ["--version"],
            "git is required for worktree operations", cancellationToken);

        // Validate at least one AI provider is available
        if (availableProviders.Count == 0)
        {
            errors.Add("No AI agent providers are available. " +
                "Agents run only in Docker: the Docker CLI must be installed and the daemon running " +
                "('docker info' must succeed), or set AgentExecutor=stub.");
        }

        // Prompt file checks
        ValidatePromptFiles(errors, config, promptBaseDirectory);

        return errors;
    }

    /// <summary>
    /// Validates prompt file existence only. Useful for testing
    /// without requiring CLI tools on PATH.
    /// </summary>
    public static List<string> ValidatePromptFiles(
        WorkflowConfig config, string promptBaseDirectory)
    {
        var errors = new List<string>();
        ValidatePromptFiles(errors, config, promptBaseDirectory);
        return errors;
    }

    /// <summary>
    /// The agent-run session-container prefixes used by the Docker
    /// executors (per <c>DockerClaudeAgentOptions</c>, <c>DockerCodexAgentOptions</c>,
    /// <c>DockerClaudeQwenAgentOptions</c>'s
    /// <c>ContainerNamePrefix</c>). Operator-managed support containers
    /// (<c>aiboard-grafana</c>, <c>aiboard-postgres</c> from docker-compose, any
    /// future <c>aiboard-*</c> services) are intentionally excluded — they are
    /// NOT orphans, and <c>docker rm -f</c> on them would break the operator's
    /// stack. Update this list when adding a new Docker-backed executor.
    /// </summary>
    private static readonly string[] OrphanRunPrefixes =
    [
        "aiboard-run-", // Claude / DockerClaude
        "aiboard-cdx-", // DockerCodex
        "aiboard-cq-",  // DockerClaudeQwen
        "aiboard-chk-", // StepCheckRunner (Phase 2 step checks)
    ];

    /// <summary>
    /// Checks for orphaned agent-run containers left by prior runs that crashed mid-cleanup.
    /// Returns the names of any running containers whose names match one of the four
    /// session-container prefixes (<see cref="OrphanRunPrefixes"/>).
    /// Callers should log a warning if the result is non-empty.
    /// Safe to call before host build (no DI dependencies).
    /// </summary>
    public static async Task<IReadOnlyList<string>> DetectOrphanedContainersAsync(
        CancellationToken cancellationToken = default)
    {
        var (success, output) = await TryRunCommandAsync(
            "docker",
            ["ps", "--filter", "name=aiboard-", "--format", "{{.Names}}"],
            cancellationToken: cancellationToken);

        if (!success || string.IsNullOrWhiteSpace(output))
            return [];

        return FilterOrphanContainerNames(output);
    }

    /// <summary>
    /// Pure helper: filters raw <c>docker ps</c> output (newline-separated container names)
    /// to only those matching one of the agent-run session-container prefixes
    /// (<see cref="OrphanRunPrefixes"/>). Operator-managed support containers
    /// (<c>aiboard-grafana</c>, <c>aiboard-postgres</c>, etc.) are excluded.
    /// Exposed internal for unit testing.
    /// </summary>
    internal static IReadOnlyList<string> FilterOrphanContainerNames(string rawDockerPsOutput)
    {
        if (string.IsNullOrWhiteSpace(rawDockerPsOutput))
            return [];

        return rawDockerPsOutput
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(name => !string.IsNullOrWhiteSpace(name)
                && OrphanRunPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)))
            .ToList();
    }

    /// <summary>
    /// Attempts to connect to PostgreSQL and execute a simple query.
    /// Returns success/failure with an error message on failure.
    /// </summary>
    public static async Task<(bool Success, string? Error)> ValidatePostgresAsync(
        string connectionString, CancellationToken cancellationToken = default)
    {
        try
        {
            var csb = new NpgsqlConnectionStringBuilder(connectionString) { Timeout = 5 };
            await using var conn = new NpgsqlConnection(csb.ConnectionString);
            await conn.OpenAsync(cancellationToken);
            await using var cmd = new NpgsqlCommand("SELECT 1", conn);
            await cmd.ExecuteScalarAsync(cancellationToken);
            return (true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false,
                $"Cannot connect to PostgreSQL. " +
                $"Ensure the database is running (docker compose up -d). Detail: {ex.Message}");
        }
    }

    // --- Private helpers ---

    /// <summary>
    /// Returns true if the Docker CLI is on PATH and the daemon is responsive.
    /// Uses <c>docker info</c> so a running daemon is required (not just the client).
    /// </summary>
    public static async Task<bool> IsDockerAvailableAsync(CancellationToken cancellationToken = default)
    {
        // First confirm the docker executable is on PATH
        if (!await IsCliAvailableAsync("docker", cancellationToken))
            return false;

        // Then verify the daemon is running
        var (success, _) = await TryRunCommandAsync("docker", ["info"], cancellationToken: cancellationToken);
        return success;
    }

    private static async Task<bool> IsCliAvailableAsync(
        string fileName, CancellationToken cancellationToken)
    {
        var (success, _) = await TryRunCommandAsync(
            fileName, ["--version"], cancellationToken: cancellationToken);
        return success;
    }

    private static async Task ValidateCliToolAsync(
        List<string> errors, string fileName, string[] args,
        string contextMessage, CancellationToken cancellationToken)
    {
        var (success, output) = await TryRunCommandAsync(fileName, args, cancellationToken: cancellationToken);
        if (!success)
        {
            errors.Add($"{contextMessage}. " +
                $"Could not run '{fileName} {string.Join(' ', args)}': {output}");
        }
    }

    private static void ValidatePromptFiles(
        List<string> errors, WorkflowConfig config,
        string promptBaseDirectory)
    {
        var checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referencedRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (_, state) in config.States)
        {
            if (!string.Equals(state.GateType, GateTypes.AgentRun, StringComparison.OrdinalIgnoreCase))
                continue;

            // Step task prompt files
            if (state.Steps is { Count: > 0 })
            {
                foreach (var step in state.Steps)
                {
                    if (!string.IsNullOrWhiteSpace(step.TaskPromptFile))
                        CheckFileExists(errors, checkedPaths,
                            step.TaskPromptFile, promptBaseDirectory,
                            $"Step '{step.Name}' taskPromptFile");

                    if (!string.IsNullOrWhiteSpace(step.Role))
                        referencedRoles.Add(step.Role);
                }
            }

            // Gate check prompt files
            if (state.GateCheck is not null)
            {
                if (!string.IsNullOrWhiteSpace(state.GateCheck.TaskPromptFile))
                    CheckFileExists(errors, checkedPaths,
                        state.GateCheck.TaskPromptFile, promptBaseDirectory,
                        $"Gate check for '{state.Name}' taskPromptFile");

                if (!string.IsNullOrWhiteSpace(state.GateCheck.Role))
                    referencedRoles.Add(state.GateCheck.Role);
            }
        }

        // Merge resolution role
        if (config.MergeResolution is not null
            && !string.IsNullOrWhiteSpace(config.MergeResolution.Role))
            referencedRoles.Add(config.MergeResolution.Role);

        // System prompt files for referenced roles only
        foreach (var roleName in referencedRoles)
        {
            if (config.Roles.TryGetValue(roleName, out var role)
                && !string.IsNullOrWhiteSpace(role.SystemPromptFile))
            {
                CheckFileExists(errors, checkedPaths,
                    role.SystemPromptFile, promptBaseDirectory,
                    $"Role '{roleName}' systemPromptFile");
            }
        }
    }

    private static void CheckFileExists(
        List<string> errors, HashSet<string> checkedPaths,
        string filePath, string baseDirectory, string context)
    {
        var resolved = Path.IsPathRooted(filePath)
            ? filePath
            : Path.Combine(baseDirectory, filePath);

        var normalized = Path.GetFullPath(resolved);

        if (!checkedPaths.Add(normalized))
            return; // already checked

        if (!File.Exists(normalized))
            errors.Add($"{context} not found: '{filePath}' " +
                $"(resolved to '{normalized}')");
    }

    private static async Task<(bool Success, string Output)> TryRunCommandAsync(
        string fileName, string[] args, int timeoutSeconds = 5,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var process = new System.Diagnostics.Process();
            process.StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };

            foreach (var arg in args)
                process.StartInfo.ArgumentList.Add(arg);

            process.Start();

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                timeoutCts.Token, cancellationToken);

            try
            {
                await process.WaitForExitAsync(linkedCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }

                if (cancellationToken.IsCancellationRequested)
                    return (false, "Validation cancelled");

                return (false, $"Command timed out after {timeoutSeconds}s");
            }

            var stdout = await process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = await process.StandardError.ReadToEndAsync(cancellationToken);

            return process.ExitCode == 0
                ? (true, stdout.Trim())
                : (false, string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim());
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (false, $"Executable not found: {ex.Message}");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to start: {ex.Message}");
        }
    }
}

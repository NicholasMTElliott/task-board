using Npgsql;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Models;

public static class PrerequisiteValidator
{
    /// <summary>
    /// Probes the local system for known AI provider CLIs.
    /// Returns the set of provider keys that are available.
    /// Safe to call before host build (no DI dependencies).
    /// </summary>
    public static async Task<HashSet<string>> DetectAvailableProvidersAsync(
        CancellationToken cancellationToken = default)
    {
        var available = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (await IsAnyCliAvailableAsync(
                OperatingSystem.IsWindows() ? ["claude.cmd", "claude.exe"] : ["claude"],
                WellKnownInstallPaths("claude"),
                cancellationToken))
            available.Add("claude-cli");

        if (await IsAnyCliAvailableAsync(
                OperatingSystem.IsWindows() ? ["codex.cmd", "codex.exe"] : ["codex"],
                WellKnownInstallPaths("codex"),
                cancellationToken))
            available.Add("codex");

        if (await IsDockerAvailableAsync(cancellationToken))
            available.Add("docker");

        return available;
    }

    /// <summary>
    /// Tries multiple executable names on PATH, then falls back to well-known install locations.
    /// Returns true if any candidate is found and responds to --version.
    /// </summary>
    private static async Task<bool> IsAnyCliAvailableAsync(
        string[] pathCandidates,
        string[] directPaths,
        CancellationToken cancellationToken)
    {
        // First: try PATH-based lookup (fast, covers most installs)
        foreach (var candidate in pathCandidates)
        {
            if (await IsCliAvailableAsync(candidate, cancellationToken))
                return true;
        }

        // Fallback: probe well-known install directories directly
        foreach (var fullPath in directPaths)
        {
            if (File.Exists(fullPath) && await IsCliAvailableAsync(fullPath, cancellationToken))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns well-known install locations for a CLI tool on the current platform.
    /// Covers npm global, user .local/bin, and nvm-for-windows paths.
    /// </summary>
    private static string[] WellKnownInstallPaths(string toolName)
    {
        var paths = new List<string>();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (OperatingSystem.IsWindows())
        {
            // Native install (Claude Desktop / standalone installer)
            paths.Add(Path.Combine(home, ".local", "bin", $"{toolName}.exe"));
            // npm global (nvm-for-windows)
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            paths.Add(Path.Combine(appData, "npm", $"{toolName}.cmd"));
            paths.Add(Path.Combine(appData, "npm", $"{toolName}.exe"));
        }
        else
        {
            // Unix: ~/.local/bin (pip/pipx), /usr/local/bin (homebrew/npm global)
            paths.Add(Path.Combine(home, ".local", "bin", toolName));
            paths.Add($"/usr/local/bin/{toolName}");
        }

        return paths.ToArray();
    }

    /// <summary>
    /// Validates that all runtime prerequisites are met for the configured
    /// providers and board. Returns a list of human-readable error messages
    /// (empty = all checks passed).
    /// </summary>
    public static async Task<List<string>> ValidateAsync(
        WorkflowConfig config,
        string boardProvider,
        HashSet<string> availableProviders,
        string promptBaseDirectory,
        GitHubProjectsOptions? githubOptions = null,
        TrelloClientOptions? trelloOptions = null,
        CancellationToken cancellationToken = default)
    {
        var errors = new List<string>();

        // Git is always required (worktree operations)
        await ValidateCliToolAsync(errors, "git", ["--version"],
            "git is required for worktree operations", cancellationToken);

        // Board-provider-specific checks
        switch (boardProvider)
        {
            case "github":
                await ValidateCliToolAsync(errors, "gh", ["--version"],
                    "gh CLI is required for GitHub Projects provider", cancellationToken);
                await ValidateGhAuthAsync(errors, cancellationToken);
                ValidateGitHubOptions(errors, githubOptions);
                break;
            case "trello":
            case "live":
                ValidateTrelloOptions(errors, trelloOptions);
                break;
            // "stub" and unrecognized → no provider checks
        }

        // Validate at least one AI provider is available
        if (availableProviders.Count == 0)
        {
            errors.Add("No AI agent providers are available. " +
                "At least one of claude-cli (Claude CLI), codex (Codex CLI), " +
                "or docker (Docker daemon) must be installed and available.");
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
    /// The four agent-run session-container prefixes used by the Docker
    /// executors (per <c>DockerClaudeAgentOptions</c>, <c>DockerCodexAgentOptions</c>,
    /// <c>DockerClaudeQwenAgentOptions</c>, <c>DockerOpenCodeAgentOptions</c>'s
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
        "aiboard-oc-",  // DockerOpenCode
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
    private static async Task<bool> IsDockerAvailableAsync(CancellationToken cancellationToken)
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

    private static async Task ValidateGhAuthAsync(List<string> errors, CancellationToken cancellationToken)
    {
        var (success, output) = await TryRunCommandAsync("gh", ["auth", "status"], cancellationToken: cancellationToken);
        if (!success)
        {
            errors.Add("gh CLI is not authenticated. " +
                $"Run 'gh auth login' with project and repo scopes. Detail: {output}");
        }
    }

    private static void ValidateGitHubOptions(
        List<string> errors, GitHubProjectsOptions? options)
    {
        if (options is null)
        {
            errors.Add("GitHubProjectsOptions not configured. " +
                "Set GitHubProjects__Owner, GitHubProjects__Repo, " +
                "and GitHubProjects__ProjectNumber environment variables.");
            return;
        }

        if (string.IsNullOrWhiteSpace(options.Owner))
            errors.Add("GitHubProjects__Owner is not set.");
        if (string.IsNullOrWhiteSpace(options.Repo))
            errors.Add("GitHubProjects__Repo is not set.");
        if (string.IsNullOrWhiteSpace(options.ProjectNumber))
            errors.Add("GitHubProjects__ProjectNumber is not set.");
    }

    private static void ValidateTrelloOptions(
        List<string> errors, TrelloClientOptions? options)
    {
        if (options is null)
        {
            errors.Add("TrelloClientOptions not configured. " +
                "Set Trello__ApiKey and Trello__ApiToken.");
            return;
        }

        if (string.IsNullOrWhiteSpace(options.ApiKey))
            errors.Add("Trello API key is not configured.");
        if (string.IsNullOrWhiteSpace(options.ApiToken))
            errors.Add("Trello API token is not configured.");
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

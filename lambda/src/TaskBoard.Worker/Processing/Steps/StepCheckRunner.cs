using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Processing.Steps;

public sealed class StepLoopOptions
{
    public const string SectionName = "StepLoop";

    /// <summary>Image the server-side check runs in. Use a project overlay image when checks need a toolchain.</summary>
    public string CheckImage { get; set; } = "aiboard-agent-sandbox:latest";
    public int CheckTimeoutSeconds { get; set; } = 900;
    public string? CheckMemory { get; set; } = "4g";
    public string? CheckCpus { get; set; } = "2";
}

public sealed record CheckResult(string Status, int? ExitCode, string Output);

/// <summary>
/// Re-runs a step's check command at the attempt's commit, in a clean checkout, inside a
/// locked-down container (no network, no capabilities, no credentials). The agent's own claim
/// that tests passed is never trusted; this result is what the owner sees as PASS/FAIL.
/// </summary>
public sealed class StepCheckRunner(StepLoopOptions options, ITenantIdentifier tenant, ILogger<StepCheckRunner> logger)
{
    public const int OutputTailChars = 8000;

    /// <summary>Delegate seam for tests: (exe, args, cwd, timeoutSeconds, ct) → (exit, stdout, stderr).</summary>
    internal Func<string, string[], string, int, CancellationToken, Task<(int, string, string)>> Run { get; set; } =
        (exe, args, cwd, timeout, ct) => ProcessRunner.RunProcessAsync(exe, args, cwd, timeout, ct, agentName: "check");

    public async Task<CheckResult> RunAsync(
        string repoPath, string commitSha, string? checkCommand, string containerTag, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(checkCommand)) return new CheckResult("none", null, "");

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var checkout = Path.Combine(Path.GetTempPath(), "aiboard-check", $"{containerTag}-{suffix}");
        var container = $"aiboard-chk-{tenant.ShortHash}-{containerTag}-{suffix}";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(checkout)!);
            await GitWorkspaceManager.RunGitAsync(repoPath, ["worktree", "add", "--detach", checkout, commitSha], ct);

            string[] args =
            [
                "run", "--rm", "--name", container,
                "--network", "none",
                "--cap-drop", "ALL",
                "--security-opt", "no-new-privileges",
                "--pids-limit", "512",
                .. (string.IsNullOrWhiteSpace(options.CheckMemory) ? Array.Empty<string>() : ["--memory", options.CheckMemory]),
                .. (string.IsNullOrWhiteSpace(options.CheckCpus) ? Array.Empty<string>() : ["--cpus", options.CheckCpus]),
                "-v", $"{DockerMountBuilderBase.NormalizeHostPath(checkout)}:/workspace",
                "-w", "/workspace",
                "--entrypoint", "sh",
                options.CheckImage,
                "-lc", checkCommand,
            ];

            logger.LogInformation("Running step check in {Container} at {Sha}: {Command}", container, commitSha, checkCommand);
            var (exit, stdout, stderr) = await Run("docker", args, checkout, options.CheckTimeoutSeconds, ct);
            var output = Tail((stdout + (stderr.Length > 0 ? "\n" + stderr : "")).Trim());

            // 125–127: docker itself failed (bad image, sh missing) — not a verdict on the work.
            if (exit is 125 or 126 or 127 && LooksLikeDockerError(stderr))
                return new CheckResult("error", exit, output);
            return new CheckResult(exit == 0 ? "pass" : "fail", exit, output);
        }
        catch (TimeoutException)
        {
            await RemoveContainerAsync(container);
            return new CheckResult("fail", null, $"Check timed out after {options.CheckTimeoutSeconds}s.");
        }
        catch (OperationCanceledException)
        {
            await RemoveContainerAsync(container);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Step check could not run");
            return new CheckResult("error", null, "The check could not run: " + ex.Message);
        }
        finally
        {
            try { await GitWorkspaceManager.RunGitAsync(repoPath, ["worktree", "remove", "--force", checkout], CancellationToken.None); }
            catch (Exception ex) { logger.LogDebug(ex, "Check worktree removal failed"); }
            try { if (Directory.Exists(checkout)) Directory.Delete(checkout, recursive: true); }
            catch (Exception ex) { logger.LogDebug(ex, "Check worktree directory removal failed"); }
            try { await GitWorkspaceManager.RunGitAsync(repoPath, ["worktree", "prune"], CancellationToken.None); }
            catch { /* best effort */ }
        }
    }

    private static bool LooksLikeDockerError(string stderr) =>
        stderr.Contains("docker", StringComparison.OrdinalIgnoreCase)
        || stderr.Contains("Unable to find image", StringComparison.OrdinalIgnoreCase)
        || stderr.Contains("OCI runtime", StringComparison.OrdinalIgnoreCase);

    private async Task RemoveContainerAsync(string container)
    {
        try { await Run("docker", ["rm", "-f", container], Path.GetTempPath(), 30, CancellationToken.None); }
        catch (Exception ex) { logger.LogDebug(ex, "docker rm -f {Container} failed", container); }
    }

    internal static string Tail(string s) => s.Length <= OutputTailChars ? s : "…" + s[^OutputTailChars..];
}

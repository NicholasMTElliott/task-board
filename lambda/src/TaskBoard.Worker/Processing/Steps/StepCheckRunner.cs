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
public sealed class StepCheckRunner(StepLoopOptions options, ProjectKey project, ILogger<StepCheckRunner> logger)
{
    public const int OutputTailChars = 8000;

    /// <summary>Delegate seam for tests: (exe, args, cwd, timeoutSeconds, ct) → (exit, stdout, stderr).</summary>
    internal Func<string, string[], string, int, CancellationToken, Task<(int, string, string)>> Run { get; set; } = RunBoundedAsync;

    /// <summary>
    /// Runs a process keeping only the last <see cref="OutputTailChars"/> of each stream while it drains,
    /// so a check that prints without end can't fill the worker's memory before the timeout.
    /// Throws <see cref="TimeoutException"/> on timeout (the caller removes the container).
    /// </summary>
    internal static async Task<(int, string, string)> RunBoundedAsync(string exe, string[] args, string cwd, int timeoutSeconds, CancellationToken ct)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(exe)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        ProcessRunner.ConfigureUtf8Io(psi);

        var stdout = new TailBuffer(OutputTailChars);
        var stderr = new TailBuffer(OutputTailChars);
        using var process = new System.Diagnostics.Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            if (ct.IsCancellationRequested) throw;
            throw new TimeoutException($"Check timed out after {timeoutSeconds}s.");
        }
        process.WaitForExit(); // flush the async readers
        return (process.ExitCode, stdout.ToString(), stderr.ToString());
    }

    /// <summary>Keeps the last <c>max</c> characters appended (thread-safe).</summary>
    internal sealed class TailBuffer(int max)
    {
        private readonly System.Text.StringBuilder _sb = new();
        private bool _dropped;

        public void AppendLine(string line)
        {
            lock (_sb)
            {
                _sb.Append(line).Append('\n');
                if (_sb.Length > max * 2) { _sb.Remove(0, _sb.Length - max); _dropped = true; }
            }
        }

        public override string ToString()
        {
            lock (_sb)
            {
                var s = _sb.ToString();
                return _dropped || s.Length > max ? "…" + s[Math.Max(0, s.Length - max)..] : s;
            }
        }
    }

    public async Task<CheckResult> RunAsync(
        string repoPath, string commitSha, string? checkCommand, string containerTag, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(checkCommand)) return new CheckResult("none", null, "");

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var checkout = Path.Combine(Path.GetTempPath(), "aiboard-check", $"{containerTag}-{suffix}");
        var container = $"aiboard-chk-{project.ShortHash}-{containerTag}-{suffix}";
        CheckMountSet? mountSet = null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(checkout)!);
            await GitWorkspaceManager.RunWorktreeGitAsync(repoPath, WorktreeAddArgs(checkout, commitSha), ct);

            try { mountSet = await DockerCheckMounts.BuildAsync(checkout, logger, ct); }
            catch (InvalidOperationException ex) { return new CheckResult("error", null, "The check could not run: " + ex.Message); }

            var args = BuildArgs(options, container, mountSet!, checkCommand);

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
            foreach (var f in mountSet?.TempFiles ?? [])
                try { File.Delete(f); } catch { /* best effort */ }
            try { await GitWorkspaceManager.RunWorktreeGitAsync(repoPath, ["worktree", "remove", "--force", checkout], CancellationToken.None); }
            catch (Exception ex) { logger.LogDebug(ex, "Check worktree removal failed"); }
            try { if (Directory.Exists(checkout)) Directory.Delete(checkout, recursive: true); }
            catch (Exception ex) { logger.LogDebug(ex, "Check worktree directory removal failed"); }
            try { await GitWorkspaceManager.RunWorktreeGitAsync(repoPath, ["worktree", "prune"], CancellationToken.None); }
            catch { /* best effort */ }
        }
    }

    /// <summary>
    /// The check's detached worktree. LF checkout regardless of the host's autocrlf, so <c>git status</c> inside
    /// the container is clean; absolute gitdir paths, so the container's <c>.git</c> override (and the gitfile
    /// parser) never meet a relative path from a host with <c>worktree.useRelativePaths</c>.
    /// </summary>
    internal static string[] WorktreeAddArgs(string checkout, string commitSha) =>
    [
        "-c", "core.autocrlf=false", "-c", "core.eol=lf", "-c", "worktree.useRelativePaths=false",
        "worktree", "add", "--detach", checkout, commitSha,
    ];

    /// <summary>The <c>docker run</c> arguments of a check: no network, no capabilities, limits, git mounts and env.</summary>
    internal static string[] BuildArgs(StepLoopOptions options, string container, CheckMountSet mountSet, string checkCommand) =>
    [
        "run", "--rm", "--name", container,
        .. (Clients.AgentRunProfile.WorkerId is { } worker ? new[] { "--label", $"{Clients.AgentRunProfile.WorkerLabel}={worker}" } : []),
        "--network", "none",
        "--cap-drop", "ALL",
        "--security-opt", "no-new-privileges",
        "--pids-limit", "512",
        .. (string.IsNullOrWhiteSpace(options.CheckMemory) ? Array.Empty<string>() : ["--memory", options.CheckMemory]),
        .. (string.IsNullOrWhiteSpace(options.CheckCpus) ? Array.Empty<string>() : ["--cpus", options.CheckCpus]),
        .. mountSet.Mounts.SelectMany(m => new[] { "-v", $"{m.HostPath}:{m.ContainerPath}{(m.ReadOnly ? ":ro" : "")}" }),
        .. mountSet.Environment.SelectMany(kv => new[] { "-e", $"{kv.Key}={kv.Value}" }),
        "-w", "/workspace",
        "--entrypoint", "sh",
        options.CheckImage,
        "-lc", checkCommand,
    ];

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

using System.Diagnostics;
using System.Text;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Processing;

/// <summary>
/// Stops a registered secret (the Claude setup token, see <see cref="SecretRedactor"/>) from being
/// committed, stored or pushed by the worker. Layers, all inactive until a secret is registered:
/// <list type="bullet">
///   <item><see cref="AfterAgentAsync"/> scans what an agent left behind, right after every agent invocation.</item>
///   <item><see cref="ThrowIfLeakOnFailureAsync"/> does the same on an exceptional exit, and a hit outranks the original failure.</item>
///   <item><see cref="GuardCommitAsync"/> is the backstop before every worker <c>git commit</c>: it reads the staged Git objects, not the working tree.</item>
///   <item><see cref="ThrowIfDecodedLeak"/> checks decoded text at the points where the worker reads an agent-written file.</item>
/// </list>
/// All of them do a streamed byte search (any size, links never followed in the working tree) and throw
/// <see cref="SecretLeakException"/> with a relative path. The content is never echoed.
/// A deliberately encoded secret (base64, split) is not caught. Deliberate exfiltration is Phase 3's job.
/// </summary>
internal static class SecretTripwire
{
    private const int ChunkBytes = 64 * 1024;
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Scans <c>.aiboard/</c> and every tracked-modified or untracked, non-ignored file in the worktree.
    /// File names are checked too. Throws <see cref="SecretLeakException"/> on the first hit.
    /// </summary>
    /// <param name="failClosed">
    /// When true, a failing <c>git status</c> throws <see cref="SecretLeakException"/> instead of scanning
    /// <c>.aiboard/</c> only. Used before any Git write the worker would make on a reused worktree.
    /// </param>
    internal static async Task AfterAgentAsync(string worktree, ILogger? logger, CancellationToken ct, bool failClosed = false)
    {
        if (!SecretRedactor.HasSecrets || !Directory.Exists(worktree)) return;

        var needles = Needles();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var aiboard = Path.Combine(worktree, WorktreeLinks.ScratchDir);
        if (Directory.Exists(aiboard) && !WorktreeLinks.IsLink(aiboard))
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint, // never follow a link
            };
            foreach (var file in Directory.EnumerateFiles(aiboard, "*", options))
            {
                ct.ThrowIfCancellationRequested();
                Check(worktree, file, needles, seen);
            }
        }

        // An isolated workspace (a plain folder, no repository) has no `git status` to ask: every file in it is scanned,
        // links never followed. Failing to enumerate is a failure, not a pass.
        if (GitWorkspaceManager.IsUntrustedWorktree(worktree))
        {
            var all = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            foreach (var file in Directory.EnumerateFiles(worktree, "*", all))
            {
                ct.ThrowIfCancellationRequested();
                Check(worktree, file, needles, seen);
            }
            return;
        }

        IReadOnlyList<string> changed;
        try
        {
            var raw = await GitBytesAsync(worktree,
                ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--no-renames"], ct);
            changed = SplitZ(Encoding.UTF8.GetString(raw)).Where(e => e.Length > 3).Select(e => e[3..]).ToList();
        }
        catch (SecretLeakException ex)
        {
            if (failClosed)
                throw new SecretLeakException(
                    "Git could not list the working files, so they cannot be checked for the Claude token; refusing to continue. " + ex.Message);
            // The commit guard still blocks a commit. Do not fail the run on a status error alone.
            logger?.LogWarning("Secret scan: git status failed in {Worktree}; scanned .aiboard/ only ({Message})", worktree, ex.Message);
            return;
        }

        foreach (var rel in changed)
        {
            ct.ThrowIfCancellationRequested();
            Check(worktree, Path.Combine(worktree, rel), needles, seen);
        }
    }

    /// <summary>
    /// Before the worker does ANY Git write on a reused worktree (a stash, a reset, a requeue that leads to one):
    /// scan the working files AND the staged blobs, and refuse if either cannot be read. A stash copies both the
    /// index and the working files into repository objects, so both must be clean first.
    /// </summary>
    internal static async Task PreGitWriteScanAsync(string worktree, ILogger? logger, CancellationToken ct)
    {
        if (!SecretRedactor.HasSecrets || !Directory.Exists(worktree)) return;
        await AfterAgentAsync(worktree, logger, ct, failClosed: true);
        await GuardCommitAsync(worktree, null, ct);
    }

    /// <summary>
    /// Checks the DECODED strings of a JSON document (property names and values). A JSON escape such as
    /// <c>s</c> hides a token from every byte and text scan; deserializing restores it. Text that is not
    /// JSON is left alone (the caller's own parse reports that).
    /// </summary>
    internal static void ThrowIfJsonDecodedLeak(string? json, string location)
    {
        if (!SecretRedactor.HasSecrets || string.IsNullOrEmpty(json)) return;
        System.Text.Json.JsonDocument doc;
        try { doc = System.Text.Json.JsonDocument.Parse(json); }
        catch (System.Text.Json.JsonException) { return; }
        using (doc)
        {
            if (JsonHolds(doc.RootElement)) throw Leak(location);
        }
    }

    private static bool JsonHolds(System.Text.Json.JsonElement e) => e.ValueKind switch
    {
        System.Text.Json.JsonValueKind.String => SecretRedactor.Contains(e.GetString() ?? ""),
        System.Text.Json.JsonValueKind.Array => e.EnumerateArray().Any(JsonHolds),
        System.Text.Json.JsonValueKind.Object => e.EnumerateObject().Any(p => SecretRedactor.Contains(p.Name) || JsonHolds(p.Value)),
        _ => false,
    };

    /// <summary>
    /// For an agent run that is already failing (rate limit, timeout, cancel, crash): scan the worktree, and on a
    /// confirmed hit throw <see cref="SecretLeakException"/> with the original failure as its inner exception.
    /// A leak outranks the original failure, so no retry, partial commit, gate or requeue follows it.
    /// A scan that cannot complete is logged and the original failure continues.
    /// </summary>
    internal static async Task ThrowIfLeakOnFailureAsync(string worktree, Exception original, ILogger? logger)
    {
        if (!SecretRedactor.HasSecrets) return;
        try
        {
            await AfterAgentAsync(worktree, logger, CancellationToken.None);
        }
        catch (SecretLeakException ex)
        {
            throw new SecretLeakException(ex.Message, original);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Secret scan after a failed agent run did not complete in {Worktree}", worktree);
        }
    }

    /// <summary>
    /// Runs one agent call and scans the worktree afterwards (<see cref="AfterAgentAsync"/>). When the call itself fails,
    /// the worktree is scanned too and a hit replaces the failure (<see cref="ThrowIfLeakOnFailureAsync"/>).
    /// Token-file and leak exceptions pass through untouched.
    /// </summary>
    internal static async Task<T> GuardAgentCallAsync<T>(
        string worktree, ILogger? logger, Func<Task<T>> call, CancellationToken ct)
    {
        T result;
        try
        {
            result = await call();
        }
        catch (Exception ex) when (SecretRedactor.HasSecrets
            && ex is not (SecretLeakException or AgentEnvironmentUnavailableException))
        {
            await ThrowIfLeakOnFailureAsync(worktree, ex, logger);
            throw;
        }
        await AfterAgentAsync(worktree, logger, ct);
        return result;
    }

    /// <summary>
    /// Backstop before a worker <c>git commit</c>. Reads what Git will commit: the staged entries from
    /// <c>git diff --cached --raw -z</c> (raw NUL-delimited, so any file name is exact) and each staged blob
    /// through <c>git cat-file</c> (a symlink entry is a blob holding its target text, so it is scanned too).
    /// Also checks the commit message. Nothing is unstaged. Throws <see cref="SecretLeakException"/>;
    /// no commit happens. Fails closed: if Git cannot supply an object, the commit is refused.
    /// </summary>
    internal static async Task GuardCommitAsync(string repoPath, string? message, CancellationToken ct)
    {
        if (!SecretRedactor.HasSecrets) return;

        if (message is not null && SecretRedactor.Contains(message))
            throw new SecretLeakException(
                "The commit message holds the Claude token. The run was stopped; nothing was committed or pushed.");

        var needles = Needles();
        var raw = await GitBytesAsync(repoPath, ["diff", "--cached", "--raw", "-z", "--no-renames"], ct);
        var tokens = Encoding.UTF8.GetString(raw).Split('\0');
        for (var i = 0; i < tokens.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var meta = tokens[i];
            if (!meta.StartsWith(':')) continue;
            if (i + 1 >= tokens.Length)
                throw new SecretLeakException("Git returned a staged entry without a path; refusing to commit.");

            var path = tokens[++i];
            if (SecretRedactor.Contains(path))
                throw Leak("(a file whose name holds the token)");

            // ":mode1 mode2 sha1 sha2 status"
            var parts = meta.Split(' ');
            if (parts.Length < 5)
                throw new SecretLeakException("Git returned an unreadable staged entry; refusing to commit.");
            var mode = parts[1];
            var sha = parts[3];
            var status = parts[4];
            if (status.StartsWith('D') || mode == "160000" || sha.All(c => c == '0')) continue; // no content, or a submodule commit

            if (await StagedBlobContainsAsync(repoPath, sha, path, needles, ct))
                throw Leak(path);
        }
    }

    /// <summary>
    /// Checks DECODED text read from an agent-written file (a JSON escape or a UTF-16 file decodes to the
    /// literal token, which a byte scan cannot see). Throws <see cref="SecretLeakException"/> on a hit.
    /// </summary>
    internal static void ThrowIfDecodedLeak(string? text, string location)
    {
        if (SecretRedactor.HasSecrets && text is not null && SecretRedactor.Contains(text))
            throw Leak(location);
    }

    private static IEnumerable<string> SplitZ(string stdout) =>
        stdout.Split('\0').Where(e => e.Length > 0 && e.Trim('\r', '\n').Length > 0);

    private static byte[][] Needles() =>
        SecretRedactor.Secrets.Select(s => ProcessRunner.Utf8NoBom.GetBytes(s)).ToArray();

    private static void Check(string root, string fullPath, IReadOnlyList<byte[]> needles, HashSet<string> seen)
    {
        var rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        if (!seen.Add(rel)) return;

        if (SecretRedactor.Contains(rel))
            throw Leak("(a file whose name holds the token)");

        if (!File.Exists(fullPath) || WorktreeLinks.HasLinkBelow(root, fullPath)) return;

        bool hit;
        try
        {
            hit = FileContains(fullPath, needles);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable file is not proof of a leak. The commit guard reads the staged object before any commit.
            return;
        }
        if (hit) throw Leak(rel);
    }

    private static SecretLeakException Leak(string relativePath) =>
        new($"The agent wrote the Claude token into {relativePath}. The run was stopped; nothing was committed or pushed.");

    internal static bool FileContains(string path, IReadOnlyList<byte[]> needles)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, bufferSize: 4096, FileOptions.SequentialScan);
        return StreamContains(stream, needles);
    }

    /// <summary>Streamed search, so content of any size is covered without loading it whole.</summary>
    internal static bool StreamContains(Stream stream, IReadOnlyList<byte[]> needles)
    {
        var longest = needles.Max(n => n.Length);
        var buffer = new byte[ChunkBytes + longest];
        var carry = 0;
        while (true)
        {
            var read = stream.Read(buffer, carry, ChunkBytes);
            if (read == 0) return false;
            var total = carry + read;
            var window = buffer.AsSpan(0, total);
            foreach (var needle in needles)
                if (window.IndexOf(needle) >= 0) return true;

            // Keep the tail so a secret that straddles two chunks is still found.
            carry = Math.Min(longest - 1, total);
            buffer.AsSpan(total - carry, carry).CopyTo(buffer);
        }
    }

    /// <summary>Cancellation-aware version of <see cref="StreamContains"/> for process pipes.</summary>
    internal static async Task<bool> StreamContainsAsync(Stream stream, IReadOnlyList<byte[]> needles, CancellationToken ct)
    {
        var longest = needles.Max(n => n.Length);
        var buffer = new byte[ChunkBytes + longest];
        var carry = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(carry, ChunkBytes), ct);
            if (read == 0) return false;
            var total = carry + read;
            var window = buffer.AsSpan(0, total);
            foreach (var needle in needles)
                if (window.IndexOf(needle) >= 0) return true;

            carry = Math.Min(longest - 1, total);
            buffer.AsSpan(total - carry, carry).CopyTo(buffer);
        }
    }

    // ── git plumbing (raw bytes, so names and content are exact) ──────────────

    private static Process StartGit(string cwd, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return Process.Start(psi) ?? throw new SecretLeakException("Git could not be started; refusing to commit.");
    }

    private static async Task<byte[]> GitBytesAsync(string cwd, string[] args, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(GitTimeout);
        using var p = StartGit(cwd, args);
        using var killOnCancel = cts.Token.Register(() => KillIfRunning(p));
        try
        {
            var err = p.StandardError.ReadToEndAsync(cts.Token);
            using var ms = new MemoryStream();
            await p.StandardOutput.BaseStream.CopyToAsync(ms, cts.Token);
            await p.WaitForExitAsync(cts.Token);
            await err;
            if (p.ExitCode != 0)
                throw new SecretLeakException($"Git could not list the changes ('git {args[0]}' failed); refusing to continue.");
            return ms.ToArray();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SecretLeakException($"Git timed out listing the changes ('git {args[0]}'); refusing to continue.");
        }
        finally
        {
            KillIfRunning(p);
        }
    }

    private static async Task<bool> StagedBlobContainsAsync(
        string cwd, string sha, string path, IReadOnlyList<byte[]> needles, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(GitTimeout);
        using var p = StartGit(cwd, ["cat-file", "blob", sha]);
        // On timeout or cancel, kill git: that closes its stdout, so even a read that is stuck returns.
        using var killOnCancel = cts.Token.Register(() => KillIfRunning(p));
        try
        {
            var err = p.StandardError.ReadToEndAsync(cts.Token);
            var hit = await StreamContainsAsync(p.StandardOutput.BaseStream, needles, cts.Token);
            if (hit) return true;
            await p.WaitForExitAsync(cts.Token);
            await err;
            if (p.ExitCode != 0)
                throw new SecretLeakException(
                    $"Git could not supply the staged content of {path}; refusing to commit.");
            return false;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SecretLeakException(
                $"Git timed out supplying the staged content of {path}; refusing to commit.");
        }
        finally
        {
            KillIfRunning(p);
        }
    }

    private static void KillIfRunning(Process p)
    {
        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best effort.
        }
    }
}

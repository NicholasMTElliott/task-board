namespace TaskBoard.Worker.Clients;

/// <summary>
/// Builds Docker volume mount specifications for running the Codex CLI
/// inside a container. Extends <see cref="DockerMountBuilderBase"/> with
/// Codex-specific credential staging.
/// </summary>
/// <remarks>
/// Produces three shared bind mounts (worktree RW, base <c>.git</c> RO, <c>.git</c>
/// file override RO) plus one read-only file mount per allowlisted credential
/// file in the staged copy of <c>~/.codex/</c>.
/// <para>
/// Per-file mounts (rather than a single dir-level mount at <c>/home/agent/.codex</c>)
/// are required for compatibility with Docker Desktop on Windows + WSL2. A bind-mounted
/// Windows-temp directory's effective permissions inside the container don't allow
/// the non-root <c>agent</c> user (UID 1000) to <c>mkdir sessions/</c> inside it
/// (EPERM via gRPC FUSE / virtiofs). Mounting individual files into the agent-owned
/// image-baked <c>/home/agent/.codex/</c> directory (created in the Dockerfile)
/// keeps the directory itself writable by the agent user, so Codex CLI's runtime
/// creation of <c>sessions/</c> and <c>log/</c> succeeds.
/// </para>
/// <para>
/// Mounted files are constrained by an explicit allowlist (<see cref="CredentialFileNames"/>)
/// rather than "every top-level file." Codex CLI 0.125.0+ writes runtime state to
/// several files in <c>~/.codex/</c> at startup (<c>models_cache.json</c>, the
/// <c>state_*.sqlite*</c> session DB, the <c>logs_*.sqlite*</c> logging DB,
/// <c>sandbox.log</c>, <c>history.jsonl</c>). Mounting those RO blocked startup
/// with "Read-only file system (os error 30)" before any agent work began;
/// mounting them RW would re-trigger the v0.0.22 dir-perms class of bug.
/// The fix is to skip them entirely — Codex regenerates fresh copies in the
/// agent-writable container directory on every run. Trade-off: ~1s extra on
/// first API call (no models_cache priming) and no command-history carryover
/// across runs (which is the right behaviour for an isolated agent anyway).
/// Privacy bonus: the operator's host-side <c>history.jsonl</c> is no longer
/// exposed to every agent.
/// </para>
/// <para>
/// Trade-off on credential mounts: Codex's runtime token refresh writes to
/// <c>auth.json</c> are silently no-op'd by the read-only mount. Functionally
/// equivalent to the prior dir-level behaviour, since the staged copy was
/// destroyed on <see cref="DockerMountContext.DisposeAsync"/> regardless —
/// refreshed tokens never reached the host's <c>~/.codex/auth.json</c>.
/// Operators re-authenticate via <c>codex login</c> on the host as before.
/// </para>
/// <para>Heavy subdirectories (<c>sessions</c>, <c>log</c>, <c>screenshots</c>)
/// are excluded from the copy. Subdirs that survive the copy are NOT mounted —
/// only top-level allowlisted files are mounted, by design, so we never
/// re-introduce the dir-level permissions issue.</para>
/// </remarks>
public sealed class DockerCodexMountBuilder(ILogger<DockerCodexMountBuilder> logger)
    : DockerMountBuilderBase
{
    /// <summary>
    /// Default container path for Codex credentials.
    /// Matches the <c>agent</c> user's home directory in the
    /// aiboard-codex-sandbox image.
    /// </summary>
    public const string DefaultCredentialMountPoint = "/home/agent/.codex";

    /// <summary>
    /// Builds a <see cref="DockerMountContext"/> containing all volume
    /// mounts and environment variables needed to run the Codex CLI agent
    /// inside a Docker container.
    /// </summary>
    public async Task<DockerMountContext> BuildAsync(
        string worktreePath,
        DockerCodexAgentOptions options,
        CancellationToken cancellationToken = default)
    {
        var mounts = new List<DockerMount>();
        var tempFiles = new List<string>();
        var tempDirs = new List<string>();
        var pathMap = new List<(string HostPrefix, string ContainerPrefix)>();

        await AddWorkspaceAndGitMountsAsync(
            worktreePath, mounts, tempFiles, pathMap, logger, cancellationToken);

        AddCredentialMount(options, mounts, tempDirs);

        var envVars = new Dictionary<string, string>
        {
            // Required because the base .git directory is mounted read-only;
            // git read commands skip index lock acquisition.
            ["GIT_OPTIONAL_LOCKS"] = "0",
            // Docker --user does not reliably update HOME. Keep Codex pointed
            // at the credential mount so root/numeric-user overrides do not
            // drift to /root/.codex and miss the staged auth files.
            ["HOME"] = ParentOfCredentialMount(
                options.CredentialMountPoint ?? DefaultCredentialMountPoint),
        };
        AddGitEnvironment(envVars);

        // Stable per-host installation_id passed via env var; the sandbox
        // entrypoint writes it into ~/.codex/installation_id at container
        // start. Avoids the EROFS / EPERM trap that hits when the host file
        // is bind-mounted (Codex 0.128.0 always opens with O_RDWR; bind-mount
        // perms on Docker Desktop Windows make chmod-to-0o644 fail). The
        // file is in installation_id.rs's "valid existing UUID → return as-is"
        // path, so Codex never actually writes — telemetry continuity is
        // preserved across runs without touching the host's ~/.codex/.
        var installationId = ResolveInstallationId(options);
        if (!string.IsNullOrEmpty(installationId))
            envVars["CODEX_INSTALLATION_ID"] = installationId;

        return new DockerMountContext(mounts, envVars, pathMap, tempFiles, tempDirs);
    }

    /// <summary>
    /// Resolves the stable per-aiboard-host Codex installation UUID. Order:
    /// (1) <see cref="DockerCodexAgentOptions.InstallationId"/> if set
    ///     (operator override — useful for fleet identity);
    /// (2) cached value at <c>&lt;UserProfile&gt;/.aiboard/codex_installation_id</c>;
    /// (3) generate a fresh UUIDv4 and persist to the cache path.
    /// </summary>
    /// <remarks>
    /// We deliberately don't read from the operator's host <c>~/.codex/installation_id</c>.
    /// Aiboard runs are agent runs — they should be a distinct install identity
    /// from the operator's interactive Codex use. Conflating the two would
    /// inflate the operator's perceived activity volume in OpenAI's metrics.
    /// </remarks>
    internal static string ResolveInstallationId(DockerCodexAgentOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.InstallationId)
            && Guid.TryParse(options.InstallationId, out var configured))
            return configured.ToString();

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home))
        {
            // Couldn't locate a per-user persistence path; fall back to a
            // process-stable UUID. Better than nothing — at least all candidates
            // in one polling process share an identity.
            return ProcessStableInstallationId.Value;
        }

        var aiboardDir = Path.Combine(home, ".aiboard");
        var idPath = Path.Combine(aiboardDir, "codex_installation_id");

        try
        {
            if (File.Exists(idPath))
            {
                var existing = File.ReadAllText(idPath).Trim();
                if (Guid.TryParse(existing, out var parsed))
                    return parsed.ToString();
            }

            Directory.CreateDirectory(aiboardDir);
            var fresh = Guid.NewGuid().ToString();
            File.WriteAllText(idPath, fresh);
            return fresh;
        }
        catch (IOException)
        {
            return ProcessStableInstallationId.Value;
        }
        catch (UnauthorizedAccessException)
        {
            return ProcessStableInstallationId.Value;
        }
    }

    internal static string ParentOfCredentialMount(string credentialMountPoint)
    {
        var trimmed = credentialMountPoint.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? "/" : trimmed[..slash];
    }

    private static class ProcessStableInstallationId
    {
        // One UUID per aiboard process, used as a last-resort fallback when
        // the cache file can't be read or written. Ensures every container
        // launched by this process shares an identity even if disk persistence
        // failed for some reason.
        public static readonly string Value = Guid.NewGuid().ToString();
    }

    private void AddCredentialMount(
        DockerCodexAgentOptions options,
        List<DockerMount> mounts,
        List<string> tempDirs)
    {
        var credPath = options.CredentialPath ?? DetectCredentialPath();
        var credMountPoint = options.CredentialMountPoint ?? DefaultCredentialMountPoint;

        if (string.IsNullOrEmpty(credPath))
        {
            logger.LogWarning(
                "No Codex credential path configured or detected — " +
                "Codex CLI may not authenticate. Run `codex login` on the host, " +
                "or set DockerAgents:Codex:CredentialPath explicitly.");
            return;
        }

        if (!Directory.Exists(credPath))
        {
            logger.LogWarning(
                "Codex credential path '{CredPath}' does not exist — " +
                "Codex CLI may not authenticate inside the container",
                credPath);
            return;
        }

        var stagedCredDir = Path.Combine(
            Path.GetTempPath(),
            $"aiboard-codex-{Guid.NewGuid():N}");
        CopyDirectoryRecursive(credPath, stagedCredDir, CredentialCopyExcludes, CredentialFileNames);
        tempDirs.Add(stagedCredDir);

        // P3-2: the staged config.toml never carries MCP servers (belt to the -c mcp_servers={} braces: config layers may merge).
        var stagedConfig = Path.Combine(stagedCredDir, "config.toml");
        if (File.Exists(stagedConfig))
            File.WriteAllText(stagedConfig, StripMcpServers(File.ReadAllText(stagedConfig)));

        // Mount each top-level file from the staged copy as a read-only file
        // mount into the agent-owned credential directory. The directory
        // itself is image-baked (Dockerfile mkdir + chown agent:agent), so
        // file-level mounts overlay on it without changing its permissions.
        // Subdirs are intentionally NOT mounted — re-introducing a dir-level
        // mount would re-trigger the bind-mount perms issue this design avoids.
        var fileCount = 0;
        foreach (var file in Directory.EnumerateFiles(stagedCredDir))
        {
            var name = Path.GetFileName(file);
            // Use forward slash for the container path even on Windows hosts;
            // ContainerPath is a Linux path and Path.Combine would emit backslashes.
            mounts.Add(new DockerMount
            {
                HostPath = NormalizeHostPath(file),
                ContainerPath = $"{credMountPoint}/{name}",
                ReadOnly = true,
            });
            fileCount++;
        }

        if (fileCount == 0)
        {
            logger.LogWarning(
                "Codex credential staging produced no files (staged from '{CredPath}'). " +
                "Codex CLI may not authenticate inside the container.",
                credPath);
            return;
        }

        logger.LogDebug(
            "Codex credential mounts (per-file RO): {CredPath} → {Staged} → {MountPoint} ({FileCount} file(s))",
            credPath, stagedCredDir, credMountPoint, fileCount);
    }

    /// <summary>
    /// Removes every <c>[mcp_servers]</c> / <c>[mcp_servers.*]</c> (and <c>[[...]]</c>) table and every top-level
    /// <c>mcp_servers</c> / <c>mcp_servers.x</c> key from a Codex <c>config.toml</c>. Line-based: a header line starts a section;
    /// a dropped section ends at the next header. Everything else is kept byte for byte.
    /// </summary>
    internal static string StripMcpServers(string toml)
    {
        var lines = toml.Replace("\r\n", "\n").Split('\n');
        var kept = new List<string>(lines.Length);
        var inMcp = false;        // inside a dropped table
        var inTable = false;      // inside any table (so a key line is not top level)
        var depth = 0;            // open [ / { of a dropped top-level value that spans lines
        foreach (var line in lines)
        {
            if (depth > 0)
            {
                depth = Math.Max(0, depth + BracketDelta(line));
                continue;
            }
            var t = line.TrimStart();
            if (t.StartsWith('['))
            {
                var name = t.TrimStart('[');
                var end = name.IndexOf(']');
                name = (end >= 0 ? name[..end] : name).Replace(" ", "").Replace("\t", "").Replace("\"", "").Replace("'", "");
                inTable = true;
                inMcp = name == "mcp_servers" || name.StartsWith("mcp_servers.", StringComparison.Ordinal);
                if (inMcp) continue;
                kept.Add(line);
                continue;
            }
            if (inMcp) continue;
            if (!inTable && IsMcpKey(t))
            {
                depth = Math.Max(0, BracketDelta(line));
                continue;
            }
            kept.Add(line);
        }
        return string.Join("\n", kept);
    }

    private static bool IsMcpKey(string trimmedLine)
    {
        var compact = trimmedLine.Replace("\"", "").Replace("'", "");
        if (!compact.StartsWith("mcp_servers", StringComparison.Ordinal)) return false;
        var rest = compact["mcp_servers".Length..].TrimStart();
        return rest.StartsWith('=') || rest.StartsWith('.');
    }

    private static int BracketDelta(string line)
    {
        var eq = line.IndexOf('=');
        var value = eq >= 0 ? line[(eq + 1)..] : line;
        var hash = value.IndexOf('#');
        if (hash >= 0) value = value[..hash];
        return value.Count(c => c is '[' or '{') - value.Count(c => c is ']' or '}');
    }

    private static readonly HashSet<string> CredentialCopyExcludes = new(StringComparer.OrdinalIgnoreCase)
    {
        // Heavy subdirectories that the agent doesn't need: prior session
        // logs, conversation rollouts, debug captures. Excluded to keep
        // per-run staging fast and small. auth.json + config.toml live at
        // the top level of ~/.codex and are always copied.
        "sessions",
        "log",
        "logs",
        "screenshots",
    };

    /// <summary>
    /// Allowlist of top-level filenames inside <c>~/.codex/</c> that are
    /// staged and mounted into the container. Anything else (including the
    /// runtime-state files Codex CLI 0.125.0+ writes at startup —
    /// <c>models_cache.json</c>, <c>state_*.sqlite*</c>, <c>logs_*.sqlite*</c>,
    /// <c>sandbox.log</c>, <c>history.jsonl</c>, <c>installation_id</c>)
    /// is skipped, so Codex regenerates fresh copies in the agent-writable
    /// container directory rather than failing on a read-only mount.
    /// </summary>
    /// <remarks>
    /// <c>installation_id</c> was previously in the allowlist for telemetry
    /// continuity, but Codex CLI 0.128.0+ rewrites it during
    /// <c>thread/start</c> session init. Mounting it RO produced
    /// <c>codex_core::session: Failed to create session: Read-only file system</c>
    /// at startup, killing every Codex candidate before any agent work began.
    /// Letting Codex regenerate a fresh per-run UUID avoids the EROFS, at the
    /// cost of telemetry treating each agent run as a new install — fine for
    /// an isolated sandboxed agent.
    /// </remarks>
    internal static readonly HashSet<string> CredentialFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "auth.json",            // OAuth tokens — required for API calls
        "config.toml",          // CLI config (model preferences, etc.)
        "cap_sid",              // capability/session ID — auth-related
        "version.json",         // last-checked CLI version metadata
        ".personality_migration", // one-time migration flag
    };

    private static void CopyDirectoryRecursive(
        string source,
        string dest,
        HashSet<string> excludeTopLevelDirs,
        HashSet<string> includeTopLevelFiles)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            if (!includeTopLevelFiles.Contains(name)) continue;
            try
            {
                File.Copy(file, Path.Combine(dest, name), overwrite: true);
            }
            catch
            {
                // Best-effort: skip files that can't be copied (locked, permissions)
            }
        }
        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            var name = Path.GetFileName(dir);
            if (excludeTopLevelDirs.Contains(name)) continue;
            CopyDirectoryRecursiveAll(dir, Path.Combine(dest, name));
        }
    }

    private static void CopyDirectoryRecursiveAll(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            try
            {
                File.Copy(file, Path.Combine(dest, Path.GetFileName(file)), overwrite: true);
            }
            catch
            {
                // Best-effort
            }
        }
        foreach (var dir in Directory.EnumerateDirectories(source))
        {
            CopyDirectoryRecursiveAll(dir, Path.Combine(dest, Path.GetFileName(dir)));
        }
    }

    /// <summary>
    /// Auto-detects the Codex CLI credential directory on the host by probing
    /// <c>~/.codex/</c>. Returns null if the directory does not exist.
    /// </summary>
    internal static string? DetectCredentialPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home)) return null;

        var codexDir = Path.Combine(home, ".codex");
        return Directory.Exists(codexDir) ? codexDir : null;
    }
}

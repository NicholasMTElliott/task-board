using Microsoft.Extensions.Logging.Abstractions;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests;

/// <summary>
/// Tests for <see cref="DockerCodexMountBuilder"/>. The shared worktree/<c>.git</c>
/// mount logic is exercised by <see cref="DockerClaudeMountBuilderTests"/>; this
/// suite focuses on the Codex-specific credential staging.
/// </summary>
/// <remarks>
/// As of v0.0.22 the builder produces per-file read-only mounts of each
/// top-level credential file rather than a single dir-level RW mount of the
/// staged copy. The change avoids a Docker Desktop Windows + WSL2 bind-mount
/// permissions issue where the in-container <c>agent</c> user could not
/// <c>mkdir sessions/</c> inside a Windows-temp-backed dir mount. The image
/// pre-creates the agent-owned <c>/home/agent/.codex/</c> directory, and per-file
/// mounts overlay credential files onto it without changing its permissions.
/// </remarks>
public class DockerCodexMountBuilderTests : IDisposable
{
    private readonly string _tempDir;
    private static readonly DockerCodexMountBuilder Builder =
        new(NullLogger<DockerCodexMountBuilder>.Instance);

    public DockerCodexMountBuilderTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "cdx-mount-builder-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private static IEnumerable<DockerMount> CredentialFileMounts(DockerMountContext ctx) =>
        ctx.Mounts.Where(m => m.ContainerPath.StartsWith(
            DockerCodexMountBuilder.DefaultCredentialMountPoint + "/", StringComparison.Ordinal));

    [Fact]
    public async Task BuildAsync_NoCredPathConfiguredAndNoneDetected_OnlyWorkspaceMounts()
    {
        // Point CredentialPath at a directory that doesn't exist so the builder
        // skips the credential mount with a warning.
        var nonexistent = Path.Combine(_tempDir, "does-not-exist");
        var options = new DockerCodexAgentOptions { CredentialPath = nonexistent };

        await using var ctx = await Builder.BuildAsync(_tempDir, options);

        Assert.DoesNotContain(ctx.Mounts,
            m => m.ContainerPath.StartsWith(
                DockerCodexMountBuilder.DefaultCredentialMountPoint, StringComparison.Ordinal));
    }

    [Fact]
    public async Task BuildAsync_CredPathExists_CreatesPerFileRoMounts_NotDirectoryRwMount()
    {
        // The headline regression guard: a single dir-level mount at
        // /home/agent/.codex (RW) was the reported failure shape — Codex
        // CLI could not mkdir sessions/ inside it on Docker Desktop Windows.
        // The fix is per-file RO mounts.
        var hostCredDir = Path.Combine(_tempDir, ".codex");
        Directory.CreateDirectory(hostCredDir);
        await File.WriteAllTextAsync(
            Path.Combine(hostCredDir, "auth.json"),
            "{\"tokens\":{\"id_token\":\"fake\"}}");
        await File.WriteAllTextAsync(
            Path.Combine(hostCredDir, "config.toml"),
            "model = \"gpt-5.4-mini\"\n");

        var options = new DockerCodexAgentOptions { CredentialPath = hostCredDir };

        await using var ctx = await Builder.BuildAsync(_tempDir, options);

        // No mount at the bare /home/agent/.codex (would re-introduce the bug).
        Assert.DoesNotContain(ctx.Mounts,
            m => m.ContainerPath == DockerCodexMountBuilder.DefaultCredentialMountPoint);

        var credMounts = CredentialFileMounts(ctx).ToList();
        Assert.Equal(2, credMounts.Count);
        Assert.All(credMounts, m => Assert.True(
            m.ReadOnly, "Per-file credential mounts must be RO."));
    }

    [Fact]
    public async Task BuildAsync_CredPathExists_FilesUnderCredentialMountPoint()
    {
        var hostCredDir = Path.Combine(_tempDir, ".codex");
        Directory.CreateDirectory(hostCredDir);
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "auth.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "config.toml"), "");

        var options = new DockerCodexAgentOptions { CredentialPath = hostCredDir };

        await using var ctx = await Builder.BuildAsync(_tempDir, options);

        var paths = CredentialFileMounts(ctx).Select(m => m.ContainerPath).ToHashSet();
        Assert.Contains($"{DockerCodexMountBuilder.DefaultCredentialMountPoint}/auth.json", paths);
        Assert.Contains($"{DockerCodexMountBuilder.DefaultCredentialMountPoint}/config.toml", paths);
    }

    [Fact]
    public async Task BuildAsync_CredPathExists_StagedCopyExistsOnDisk()
    {
        // Per-file mounts still use a per-run staged copy under %TEMP%.
        // The HostPath of each credential mount points into that staged dir,
        // and the file content is the operator's original.
        var hostCredDir = Path.Combine(_tempDir, ".codex");
        Directory.CreateDirectory(hostCredDir);
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "auth.json"),
            "{\"tokens\":{\"id_token\":\"original\"}}");

        var options = new DockerCodexAgentOptions { CredentialPath = hostCredDir };

        await using var ctx = await Builder.BuildAsync(_tempDir, options);

        var authMount = CredentialFileMounts(ctx).Single(m => m.ContainerPath.EndsWith("/auth.json"));
        Assert.True(File.Exists(authMount.HostPath));
        Assert.NotEqual(Path.Combine(hostCredDir, "auth.json"), authMount.HostPath);
        Assert.Contains("aiboard-codex-", authMount.HostPath);
        Assert.Equal(
            "{\"tokens\":{\"id_token\":\"original\"}}",
            await File.ReadAllTextAsync(authMount.HostPath));
    }

    [Fact]
    public async Task BuildAsync_CredPathExists_HostDirNeverMutated_RegressionGuard()
    {
        // Even though credentials are now mounted RO into the container, the
        // host's ~/.codex/ must remain untouched by aiboard's staging — only
        // the per-run temp dir is touched. This test simulates writing to the
        // staged copy (still possible host-side, since file system perms
        // aren't enforced from the host) and verifies the original is intact.
        var hostCredDir = Path.Combine(_tempDir, ".codex");
        Directory.CreateDirectory(hostCredDir);
        var authPath = Path.Combine(hostCredDir, "auth.json");
        await File.WriteAllTextAsync(authPath, "{\"original\":true}");
        var originalContent = await File.ReadAllTextAsync(authPath);
        var originalMtime = File.GetLastWriteTimeUtc(authPath);

        var options = new DockerCodexAgentOptions { CredentialPath = hostCredDir };

        await using (var ctx = await Builder.BuildAsync(_tempDir, options))
        {
            var stagedAuth = CredentialFileMounts(ctx)
                .Single(m => m.ContainerPath.EndsWith("/auth.json"))
                .HostPath;
            await File.WriteAllTextAsync(stagedAuth, "{\"modified\":true}");
        }

        Assert.Equal(originalContent, await File.ReadAllTextAsync(authPath));
        Assert.Equal(originalMtime, File.GetLastWriteTimeUtc(authPath));
    }

    [Fact]
    public async Task BuildAsync_CredPathExists_ExcludesHeavySubdirectories()
    {
        var hostCredDir = Path.Combine(_tempDir, ".codex");
        Directory.CreateDirectory(hostCredDir);
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "auth.json"), "{}");

        var sessionsDir = Path.Combine(hostCredDir, "sessions");
        Directory.CreateDirectory(sessionsDir);
        await File.WriteAllTextAsync(
            Path.Combine(sessionsDir, "history.jsonl"),
            "should-not-be-copied");

        var options = new DockerCodexAgentOptions { CredentialPath = hostCredDir };

        await using var ctx = await Builder.BuildAsync(_tempDir, options);

        var stagedDir = Path.GetDirectoryName(
            CredentialFileMounts(ctx).First().HostPath)!;
        Assert.True(File.Exists(Path.Combine(stagedDir, "auth.json")));
        Assert.False(Directory.Exists(Path.Combine(stagedDir, "sessions")));
    }

    [Fact]
    public async Task BuildAsync_NoSubdirMounts_RegressionGuard()
    {
        // Even if a non-excluded subdirectory survives the copy (e.g. a future
        // ".codex/profiles" the operator created), it must NOT be mounted.
        // Mounting a subdir would re-introduce the dir-level perms issue this
        // design specifically avoids.
        var hostCredDir = Path.Combine(_tempDir, ".codex");
        Directory.CreateDirectory(hostCredDir);
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "auth.json"), "{}");

        // A subdir not in the exclude list — gets copied to the staged dir but
        // must NOT be mounted.
        var profilesDir = Path.Combine(hostCredDir, "profiles");
        Directory.CreateDirectory(profilesDir);
        await File.WriteAllTextAsync(Path.Combine(profilesDir, "default.toml"), "");

        var options = new DockerCodexAgentOptions { CredentialPath = hostCredDir };

        await using var ctx = await Builder.BuildAsync(_tempDir, options);

        var paths = CredentialFileMounts(ctx).Select(m => m.ContainerPath).ToList();
        Assert.Single(paths,
            p => p == $"{DockerCodexMountBuilder.DefaultCredentialMountPoint}/auth.json");
        Assert.DoesNotContain(paths,
            p => p.Contains("/profiles", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BuildAsync_CustomCredentialMountPoint_Honoured()
    {
        var hostCredDir = Path.Combine(_tempDir, ".codex");
        Directory.CreateDirectory(hostCredDir);
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "auth.json"), "{}");

        var options = new DockerCodexAgentOptions
        {
            CredentialPath = hostCredDir,
            CredentialMountPoint = "/opt/codex-creds",
        };

        await using var ctx = await Builder.BuildAsync(_tempDir, options);

        var customMount = ctx.Mounts.FirstOrDefault(m => m.ContainerPath == "/opt/codex-creds/auth.json");
        Assert.NotNull(customMount);
        Assert.True(customMount.ReadOnly);
    }

    [Fact]
    public async Task BuildAsync_StagedDirHasNoTopLevelFiles_NoCredentialMountsButTempDirStillCleanedUp()
    {
        // Edge case: operator's ~/.codex/ contains only an excluded subdirectory
        // (e.g. just sessions/), no top-level files. After exclusion-aware copy
        // the staged dir ends up empty. The builder must NOT add mounts pointing
        // at non-existent files, AND must still register the staged dir for
        // cleanup so we don't leak temp dirs across runs.
        var hostCredDir = Path.Combine(_tempDir, ".codex");
        Directory.CreateDirectory(hostCredDir);
        // Only an excluded subdir; nothing at the top level.
        Directory.CreateDirectory(Path.Combine(hostCredDir, "sessions"));
        await File.WriteAllTextAsync(
            Path.Combine(hostCredDir, "sessions", "history.jsonl"), "noise");

        var options = new DockerCodexAgentOptions { CredentialPath = hostCredDir };

        // Capture the staged dir's path before disposal so we can assert it was deleted.
        string? stagedDirPath;
        await using (var ctx = await Builder.BuildAsync(_tempDir, options))
        {
            Assert.Empty(CredentialFileMounts(ctx));

            // Reach into the temp-dir tracker indirectly: the builder always names
            // staged dirs `aiboard-codex-{guid}` under Path.GetTempPath(). Even
            // when no file mounts exist, the staged dir was created (and registered
            // for cleanup) so we can find it by enumerating temp.
            stagedDirPath = Directory
                .EnumerateDirectories(Path.GetTempPath(), "aiboard-codex-*")
                .OrderByDescending(d => Directory.GetCreationTimeUtc(d))
                .FirstOrDefault();
            Assert.NotNull(stagedDirPath);
            Assert.True(Directory.Exists(stagedDirPath));
        }

        // After disposal, the staged dir must be gone — pin the cleanup path.
        Assert.False(Directory.Exists(stagedDirPath),
            "Staged credential dir must be cleaned up on DockerMountContext disposal " +
            "even when it produced zero file mounts.");
    }

    [Fact]
    public async Task BuildAsync_RuntimeStateFiles_NotCopiedAndNotMounted()
    {
        // Codex CLI 0.125.0+ writes runtime state to several files in
        // ~/.codex/ at startup. If we mount those RO, Codex fails immediately
        // with "Read-only file system (os error 30)" before any agent work
        // begins. The fix is to skip them entirely — they must not appear in
        // the staged dir AND must not appear in the mount list.
        var hostCredDir = Path.Combine(_tempDir, ".codex");
        Directory.CreateDirectory(hostCredDir);
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "auth.json"), "{}");
        // Runtime state files Codex writes at startup:
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "models_cache.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "state_5.sqlite"), "");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "state_5.sqlite-shm"), "");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "state_5.sqlite-wal"), "");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "logs_2.sqlite"), "");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "sandbox.log"), "");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "history.jsonl"), "");

        var options = new DockerCodexAgentOptions { CredentialPath = hostCredDir };

        await using var ctx = await Builder.BuildAsync(_tempDir, options);

        var stagedDir = Path.GetDirectoryName(
            CredentialFileMounts(ctx).First().HostPath)!;

        // Runtime state files MUST NOT be in the staged dir.
        Assert.False(File.Exists(Path.Combine(stagedDir, "models_cache.json")));
        Assert.False(File.Exists(Path.Combine(stagedDir, "state_5.sqlite")));
        Assert.False(File.Exists(Path.Combine(stagedDir, "state_5.sqlite-shm")));
        Assert.False(File.Exists(Path.Combine(stagedDir, "state_5.sqlite-wal")));
        Assert.False(File.Exists(Path.Combine(stagedDir, "logs_2.sqlite")));
        Assert.False(File.Exists(Path.Combine(stagedDir, "sandbox.log")));
        Assert.False(File.Exists(Path.Combine(stagedDir, "history.jsonl")));

        // Runtime state files MUST NOT be mounted.
        var paths = CredentialFileMounts(ctx).Select(m => m.ContainerPath).ToList();
        Assert.DoesNotContain(paths, p => p.EndsWith("/models_cache.json", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.Contains("/state_", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.Contains("/logs_", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.EndsWith("/sandbox.log", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.EndsWith("/history.jsonl", StringComparison.Ordinal));

        // auth.json IS still mounted.
        Assert.Contains(paths, p => p.EndsWith("/auth.json", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BuildAsync_AllCredentialFiles_CopiedAndMountedRo()
    {
        // Pin every entry in the credential allowlist: auth.json, config.toml,
        // cap_sid, version.json, .personality_migration.
        // Each must be staged and mounted RO at /home/agent/.codex/<name>.
        // installation_id is intentionally NOT in the allowlist — see
        // BuildAsync_InstallationId_NotMounted_RegressionGuard.
        var hostCredDir = Path.Combine(_tempDir, ".codex");
        Directory.CreateDirectory(hostCredDir);
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "auth.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "config.toml"), "");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "cap_sid"), "x");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "version.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, ".personality_migration"), "");

        var options = new DockerCodexAgentOptions { CredentialPath = hostCredDir };

        await using var ctx = await Builder.BuildAsync(_tempDir, options);

        var paths = CredentialFileMounts(ctx).Select(m => m.ContainerPath).ToHashSet();
        Assert.Contains($"{DockerCodexMountBuilder.DefaultCredentialMountPoint}/auth.json", paths);
        Assert.Contains($"{DockerCodexMountBuilder.DefaultCredentialMountPoint}/config.toml", paths);
        Assert.Contains($"{DockerCodexMountBuilder.DefaultCredentialMountPoint}/cap_sid", paths);
        Assert.Contains($"{DockerCodexMountBuilder.DefaultCredentialMountPoint}/version.json", paths);
        Assert.Contains($"{DockerCodexMountBuilder.DefaultCredentialMountPoint}/.personality_migration", paths);

        Assert.All(CredentialFileMounts(ctx),
            m => Assert.True(m.ReadOnly, "Credential mounts must be RO"));
    }

    [Fact]
    public async Task BuildAsync_InstallationId_NotMounted_RegressionGuard()
    {
        // Codex CLI 0.128.0+ rewrites ~/.codex/installation_id during
        // thread/start session init. Mounting it RO produced
        // "codex_core::session: Failed to create session: Read-only file system
        // (os error 30)" at startup, killing every Codex candidate before any
        // agent work began. Letting Codex regenerate a fresh per-run UUID
        // avoids the EROFS. This guard fires if anyone re-adds installation_id
        // to the allowlist.
        var hostCredDir = Path.Combine(_tempDir, ".codex");
        Directory.CreateDirectory(hostCredDir);
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "auth.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "installation_id"), "abc-123");

        var options = new DockerCodexAgentOptions { CredentialPath = hostCredDir };

        await using var ctx = await Builder.BuildAsync(_tempDir, options);

        var stagedDir = ctx.TempDirectories.Single(d => d.Contains("aiboard-codex-"));
        Assert.False(File.Exists(Path.Combine(stagedDir, "installation_id")),
            "installation_id must not be staged — Codex 0.128.0+ rewrites it during session init");

        var paths = CredentialFileMounts(ctx).Select(m => m.ContainerPath).ToList();
        Assert.DoesNotContain(paths, p => p.EndsWith("/installation_id", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BuildAsync_CodexCredentialMountFailureShape_RegressionGuard()
    {
        // Reproduces the exact set of files observed in the failing
        // ~/.codex/ staging dir from the v0.0.22→v0.0.23 field report
        // (card 4 polling run). Pre-fix, every file shown here was
        // mounted RO, and Codex CLI's startup write to models_cache.json
        // and state_5.sqlite failed with "Read-only file system (os error 30)".
        // Post-fix, only the six allowlisted credential files are mounted.
        var hostCredDir = Path.Combine(_tempDir, ".codex");
        Directory.CreateDirectory(hostCredDir);

        // Allowlisted (must be mounted):
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "auth.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "config.toml"), "");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "cap_sid"), "x");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "version.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, ".personality_migration"), "");

        // Runtime state (must NOT be mounted) — including installation_id,
        // which Codex 0.128.0+ rewrites at session init:
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "installation_id"), "x");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "models_cache.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "state_5.sqlite"), "");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "state_5.sqlite-shm"), "");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "state_5.sqlite-wal"), "");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "logs_2.sqlite"), "");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "logs_2.sqlite-shm"), "");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "logs_2.sqlite-wal"), "");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "sandbox.log"), "");
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "history.jsonl"), "");

        var options = new DockerCodexAgentOptions { CredentialPath = hostCredDir };

        await using var ctx = await Builder.BuildAsync(_tempDir, options);

        var paths = CredentialFileMounts(ctx).Select(m => m.ContainerPath).ToList();
        Assert.Equal(5, paths.Count);

        // Headline regression guard: none of the files Codex needs to write
        // at startup may appear in the mount list.
        Assert.DoesNotContain(paths, p => p.EndsWith("/installation_id", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.EndsWith("/models_cache.json", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.Contains("/state_", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.Contains("/logs_", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.EndsWith("/sandbox.log", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.EndsWith("/history.jsonl", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BuildAsync_Always_SetsGitSafeDirectoryForWorkspace()
    {
        await using var ctx = await Builder.BuildAsync(_tempDir, new DockerCodexAgentOptions
        {
            CredentialPath = Path.Combine(_tempDir, "missing"),
        });

        Assert.Equal("1", ctx.EnvironmentVariables["GIT_CONFIG_COUNT"]);
        Assert.Equal("safe.directory", ctx.EnvironmentVariables["GIT_CONFIG_KEY_0"]);
        Assert.Equal("/workspace", ctx.EnvironmentVariables["GIT_CONFIG_VALUE_0"]);
    }

    [Fact]
    public async Task BuildAsync_AlwaysIncludesGitOptionalLocksZero()
    {
        await using var ctx = await Builder.BuildAsync(_tempDir, new DockerCodexAgentOptions
        {
            CredentialPath = Path.Combine(_tempDir, "missing"),
        });

        Assert.True(ctx.EnvironmentVariables.TryGetValue("GIT_OPTIONAL_LOCKS", out var value));
        Assert.Equal("0", value);
    }

    [Fact]
    public async Task BuildAsync_SetsHomeToCredentialMountParent()
    {
        await using var ctx = await Builder.BuildAsync(_tempDir, new DockerCodexAgentOptions
        {
            CredentialPath = Path.Combine(_tempDir, "missing"),
            CredentialMountPoint = "/opt/codex-creds",
        });

        Assert.True(ctx.EnvironmentVariables.TryGetValue("HOME", out var home));
        Assert.Equal("/opt", home);
    }

    [Theory]
    [InlineData("/home/agent/.codex", "/home/agent")]
    [InlineData("/home/agent/.codex/", "/home/agent")]
    [InlineData("/codex", "/")]
    public void ParentOfCredentialMount_ReturnsHomeParent(string mountPoint, string expected)
    {
        Assert.Equal(expected, DockerCodexMountBuilder.ParentOfCredentialMount(mountPoint));
    }

    [Fact]
    public async Task BuildAsync_SetsCodexInstallationIdEnvVar()
    {
        // Phase 2: aiboard's per-host installation_id is passed to the
        // sandbox via env var; the entrypoint script writes it into
        // ~/.codex/installation_id agent-owned, sidestepping the EROFS
        // bind-mount problem.
        await using var ctx = await Builder.BuildAsync(_tempDir, new DockerCodexAgentOptions
        {
            CredentialPath = Path.Combine(_tempDir, "missing"),
        });

        Assert.True(ctx.EnvironmentVariables.TryGetValue("CODEX_INSTALLATION_ID", out var value));
        Assert.True(Guid.TryParse(value, out _),
            $"CODEX_INSTALLATION_ID must be a valid UUID, got '{value}'");
    }

    [Fact]
    public void ResolveInstallationId_ExplicitOverride_TakesPrecedence()
    {
        var explicitId = "11111111-2222-3333-4444-555555555555";
        var resolved = DockerCodexMountBuilder.ResolveInstallationId(
            new DockerCodexAgentOptions { InstallationId = explicitId });

        Assert.Equal(explicitId, resolved);
    }

    [Fact]
    public void ResolveInstallationId_InvalidExplicitOverride_FallsBackToCacheOrFresh()
    {
        // Garbage in InstallationId shouldn't propagate to the env var —
        // the entrypoint would reject it anyway, but rejecting earlier means
        // a clearer log line and cache-backed continuity.
        var resolved = DockerCodexMountBuilder.ResolveInstallationId(
            new DockerCodexAgentOptions { InstallationId = "not-a-uuid" });

        Assert.True(Guid.TryParse(resolved, out _));
    }

    [Fact]
    public void ResolveInstallationId_NoOverride_StableAcrossInvocations()
    {
        // Two back-to-back calls must return the same UUID — that's the
        // whole point of "stable per-host". The cache file at
        // <UserProfile>/.aiboard/codex_installation_id ensures continuity
        // across aiboard process restarts too, but at minimum within one
        // process the value must be identical.
        var first = DockerCodexMountBuilder.ResolveInstallationId(new DockerCodexAgentOptions());
        var second = DockerCodexMountBuilder.ResolveInstallationId(new DockerCodexAgentOptions());

        Assert.Equal(first, second);
        Assert.True(Guid.TryParse(first, out _));
    }

    // ── P3-2: the staged config.toml carries no MCP servers ──────────────────

    private const string SampleToml =
        "model = \"gpt-5.4-mini\"\n" +
        "mcp_servers.top = { command = \"x\" }\n" +
        "mcp_servers = { a = { command = \"y\" } }\n" +
        "\n" +
        "[projects.\"/w\"]\n" +
        "trust_level = \"trusted\"\n" +
        "\n" +
        "[mcp_servers]\n" +
        "keep = \"no\"\n" +
        "\n" +
        "[mcp_servers.github]\n" +
        "command = \"npx\"\n" +
        "args = [\"-y\",\n  \"srv\"]\n" +
        "\n" +
        "[mcp_servers.github.env]\n" +
        "TOKEN = \"t\"\n" +
        "\n" +
        "[ \"mcp_servers\".quoted ]\n" +
        "command = \"z\"\n" +
        "\n" +
        "[[mcp_servers.list]]\n" +
        "command = \"w\"\n" +
        "\n" +
        "[mcp_serversX]\n" +
        "stay = 1\n" +
        "\n" +
        "[tui]\n" +
        "notifications = true\n";

    [Fact]
    public void StripMcpServers_RemovesEveryMcpTableAndKey_KeepsTheRest()
    {
        var result = DockerCodexMountBuilder.StripMcpServers(SampleToml);
        Assert.DoesNotContain("mcp_servers.", result);
        Assert.DoesNotContain("command", result);
        Assert.DoesNotContain("TOKEN", result);
        Assert.DoesNotContain("srv", result);
        Assert.DoesNotContain("keep", result);
        Assert.Contains("model = \"gpt-5.4-mini\"", result);
        Assert.Contains("[projects.\"/w\"]", result);
        Assert.Contains("trust_level = \"trusted\"", result);
        Assert.Contains("[mcp_serversX]", result);
        Assert.Contains("stay = 1", result);
        Assert.Contains("[tui]", result);
        Assert.Contains("notifications = true", result);
    }

    [Fact]
    public void StripMcpServers_NoMcp_ReturnsTheTextUnchanged()
    {
        const string plain = "model = \"x\"\n\n[tui]\nnotifications = true\n";
        Assert.Equal(plain, DockerCodexMountBuilder.StripMcpServers(plain));
    }

    [Fact]
    public async Task BuildAsync_StagedConfigToml_HasNoMcpServers_HostFileUntouched()
    {
        var hostCredDir = Path.Combine(_tempDir, ".codex");
        Directory.CreateDirectory(hostCredDir);
        await File.WriteAllTextAsync(Path.Combine(hostCredDir, "auth.json"), "{}");
        var hostConfig = Path.Combine(hostCredDir, "config.toml");
        await File.WriteAllTextAsync(hostConfig, SampleToml);

        await using var ctx = await Builder.BuildAsync(_tempDir, new DockerCodexAgentOptions { CredentialPath = hostCredDir });

        var mount = Assert.Single(ctx.Mounts, m => m.ContainerPath.EndsWith("/config.toml", StringComparison.Ordinal));
        var staged = await File.ReadAllTextAsync(mount.HostPath);
        Assert.DoesNotContain("command", staged);
        Assert.DoesNotContain("[mcp_servers]", staged);
        Assert.Contains("[tui]", staged);
        Assert.Equal(SampleToml, await File.ReadAllTextAsync(hostConfig));
    }
}

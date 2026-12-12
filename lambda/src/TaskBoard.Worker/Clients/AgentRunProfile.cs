using System.Globalization;
using System.Text.RegularExpressions;

namespace TaskBoard.Worker.Clients;

/// <summary>Which sandbox family an agent container belongs to (the profile differs slightly per family).</summary>
public enum AgentKind
{
    Claude,
    ClaudeQwen,
    Codex,
}

/// <summary>
/// The one hardened <c>docker run</c> profile every agent container gets (P3-1, D21): internal network with the
/// egress proxy as its only exit, a dead DNS upstream, no capabilities, no privilege gain, read-only root, tmpfs
/// for the places a CLI must write, limits, and proxy env. Each Docker executor inserts <see cref="Build"/> right
/// after <c>--name</c>. The worktree and the per-run credential mounts are the only other writable paths.
/// </summary>
public static class AgentRunProfile
{
    /// <summary>
    /// Internal Docker network (no route out), created by docker-compose.yml. Since P3-6 it is the services' home network and the
    /// anchor of the checks; an agent container runs on a leased <see cref="NetworkSlots"/> slot instead, alone.
    /// </summary>
    public const string AgentsNetwork = "aiboard-agents";

    /// <summary>Container name of the egress proxy (docker-compose.yml, scripts/egress-proxy.ps1).</summary>
    public const string ProxyContainer = "aiboard-egress-proxy";

    /// <summary>Proxy address as agents see it (the compose service name resolves on <see cref="AgentsNetwork"/>).</summary>
    public const string ProxyUrl = "http://egress-proxy:3128";

    /// <summary>Container name of the model gateway (docker-compose.yml, scripts/egress-proxy.ps1).</summary>
    public const string ModelGatewayContainer = "aiboard-model-gw";

    /// <summary>The gateway's compose service name, which resolves on <see cref="AgentsNetwork"/>.</summary>
    public const string ModelGatewayHost = "model-gw";

    /// <summary>Container name of the tool gateway (docker-compose.yml, scripts/egress-proxy.ps1).</summary>
    public const string ToolGatewayContainer = "aiboard-tool-gw";

    /// <summary>The tool gateway's compose service name, which resolves on <see cref="AgentsNetwork"/>.</summary>
    public const string ToolGatewayHost = "tool-gw";

    /// <summary>The internal network of the tool gateway, web reader and SearXNG. Agents are never on it.</summary>
    public const string ToolsNetwork = "aiboard-tools";

    /// <summary>
    /// Nothing answers here (TEST-NET-1, RFC 5737). With it as the only upstream, Docker's embedded resolver still
    /// answers container names but cannot forward an outside name anywhere.
    /// </summary>
    public const string DeadDns = "192.0.2.1";

    /// <summary>The local-LLM stack's network; the proxy (never the agent) is attached to it.</summary>
    public const string LlmNetwork = "llm-net";

    /// <summary>Home of the sandbox user, replaced by a tmpfs.</summary>
    public const string HomeDir = "/home/agent";

    /// <summary>Size of the Codex <c>~/.codex</c> tmpfs (credential files are bound inside it).</summary>
    public const string CodexHomeSize = "64m";

    /// <summary>
    /// The network name used in an argument list that was built without a lease (tests of the argument builders only). It does not
    /// exist, so a container started with it would fail to start: a missed lease fails closed instead of landing on a shared network.
    /// </summary>
    public const string UnleasedNetwork = "aiboard-unleased";

    /// <summary>
    /// Test seam: lets the Docker executors run without a <see cref="INetworkSlots"/> (a unit test with a fake process runner).
    /// Set once by the test assembly; production never sets it. An executor constructed with <c>allowUnleased: false</c> ignores it.
    /// </summary>
    internal static bool AllowUnleasedForTests { get; set; }

    /// <summary>Size of the Claude <c>~/.claude</c> tmpfs (session-env and CLI state).</summary>
    public const string ClaudeConfigSize = "64m";

    /// <summary>
    /// The <c>docker run</c> flags of the profile, in the order they must appear. <paramref name="network"/> is the slot network
    /// the run leased (<see cref="NetworkSlots"/>, P3-6) and is required: there is no default, so no code path can fall back to a
    /// shared network.
    /// </summary>
    public static IReadOnlyList<string> Build(DockerAgentOptionsBase o, AgentKind kind, string network, bool withTools = false)
    {
        if (string.IsNullOrWhiteSpace(network))
            throw new ArgumentException("An agent container needs the slot network it leased.", nameof(network));
        var problems = LimitProblems(o);
        if (problems.Count > 0)
            throw new InvalidOperationException(string.Join(" ", problems));

        var (uid, gid) = ResolveIds(o);
        var owner = $"uid={uid.ToString(CultureInfo.InvariantCulture)},gid={gid.ToString(CultureInfo.InvariantCulture)}";
        var args = new List<string>
        {
            "--network", network,
            "--dns", DeadDns,
            "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges",
            "--read-only",
            "--tmpfs", $"/tmp:rw,exec,nosuid,nodev,size={o.TmpSize}",
            "--tmpfs", $"{HomeDir}:rw,exec,nosuid,nodev,size={o.HomeSize},{owner}",
        };
        if (kind == AgentKind.Codex)
            args.AddRange(["--tmpfs", $"{HomeDir}/.codex:rw,nosuid,nodev,size={CodexHomeSize},{owner}"]);
        // The Claude CLI writes ~/.claude/session-env (the Bash tool) and caches there. A bind-mounted host folder would belong to the
        // worker's uid, not the agent's, so on a Linux host that write fails (EACCES). Its own tmpfs, owned by the agent, avoids it
        // and never lets a host user plant hooks or settings there. Qwen's two config files are bound read-only inside it.
        if (kind is AgentKind.Claude or AgentKind.ClaudeQwen)
            args.AddRange(["--tmpfs", $"{HomeDir}/.claude:rw,nosuid,nodev,size={ClaudeConfigSize},{owner}"]);

        if (WorkerId is { } worker) args.AddRange(["--label", $"{WorkerLabel}={worker}"]);

        args.AddRange([
            "--pids-limit", o.PidsLimit.ToString(CultureInfo.InvariantCulture),
            "--memory", o.MemoryLimit,
            "--cpus", o.CpuLimit,
        ]);

        foreach (var name in new[] { "HTTPS_PROXY", "HTTP_PROXY", "https_proxy", "http_proxy" })
            args.AddRange(["-e", $"{name}={ProxyUrl}"]);
        // Claude reaches the model gateway directly on the agents network; it must not go through the proxy (P3-b).
        // The tool gateway (P3-3) the same way: a direct hop on the agents network, never through the proxy.
        var noProxy = kind == AgentKind.Claude ? $"localhost,127.0.0.1,{ModelGatewayHost}" : "localhost,127.0.0.1";
        if (withTools && kind == AgentKind.Claude) noProxy += $",{ToolGatewayHost}";
        foreach (var name in new[] { "NO_PROXY", "no_proxy" })
            args.AddRange(["-e", $"{name}={noProxy}"]);

        // The Qwen builder sets this one itself, behind its DisableNonessentialTraffic option.
        if (kind == AgentKind.Claude)
            args.AddRange(["-e", "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1"]);

        return args;
    }

    /// <summary>
    /// <c>docker run</c> flags for the one-off performance-volume init container (still root: it chowns the volume).
    /// No network, only the three capabilities chown needs, small limits.
    /// </summary>
    public static IReadOnlyList<string> VolumeInitFlags() =>
    [
        "--network", "none",
        "--cap-drop", "ALL",
        "--cap-add", "CHOWN",
        "--cap-add", "DAC_OVERRIDE",
        "--cap-add", "FOWNER",
        "--security-opt", "no-new-privileges",
        "--read-only",
        "--pids-limit", "64",
        "--memory", "256m",
    ];

    /// <summary>Appended to an exit-137 failure: the usual cause under the profile's limits is running out of memory.</summary>
    public static string KilledHint(DockerAgentOptionsBase o, string section) =>
        $"\nExit 137 means the container was killed, most often because it ran out of memory (limit {o.MemoryLimit}; the {o.TmpSize} /tmp and {o.HomeSize} home tmpfs count against it). " +
        $"Raise {section}:MemoryLimit if the agent legitimately needs more.";

    /// <summary>
    /// uid/gid that own the tmpfs home: from <see cref="DockerAgentOptionsBase.ContainerUser"/> when it is numeric
    /// (<c>1000</c> or <c>1000:1000</c>), else <see cref="DockerAgentOptionsBase.AgentUid"/>/<c>AgentGid</c>.
    /// </summary>
    public static (int Uid, int Gid) ResolveIds(DockerAgentOptionsBase o)
    {
        var user = o.ContainerUser?.Trim();
        if (!string.IsNullOrEmpty(user))
        {
            var parts = user.Split(':', 2);
            if (int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var uid))
            {
                var gid = parts.Length == 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var g)
                    ? g
                    : uid;
                return (uid, gid);
            }
        }
        return (o.AgentUid, o.AgentGid);
    }

    /// <summary>Problems with the limit and tmpfs settings (blank, 0, malformed). Empty = fine.</summary>
    public static IReadOnlyList<string> LimitProblems(DockerAgentOptionsBase o)
    {
        var list = new List<string>();
        if (!IsMemory(o.MemoryLimit)) list.Add($"MemoryLimit '{o.MemoryLimit}' must be a positive size such as 6g (blank or 0 is not allowed).");
        if (!IsCpus(o.CpuLimit)) list.Add($"CpuLimit '{o.CpuLimit}' must be a positive number such as 2 (blank or 0 is not allowed).");
        if (o.PidsLimit <= 0) list.Add("PidsLimit must be positive.");
        if (!IsMemory(o.TmpSize)) list.Add($"TmpSize '{o.TmpSize}' must be a positive size such as 512m.");
        if (!IsMemory(o.HomeSize)) list.Add($"HomeSize '{o.HomeSize}' must be a positive size such as 1g.");
        if (o.AgentUid < 0 || o.AgentGid < 0) list.Add("AgentUid and AgentGid must not be negative.");
        return list;
    }

    /// <summary>A positive size: digits with an optional b/k/m/g suffix (no 0, no blank).</summary>
    public static bool IsMemory(string? value) =>
        !string.IsNullOrWhiteSpace(value) && Regex.IsMatch(value.Trim(), @"^[1-9][0-9]*[bBkKmMgG]?$");

    /// <summary>A positive decimal number (no 0, no blank, no exponent).</summary>
    public static bool IsCpus(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && Regex.IsMatch(value.Trim(), @"^[0-9]+(\.[0-9]+)?$")
        && decimal.Parse(value.Trim(), CultureInfo.InvariantCulture) > 0;

    // ── AdditionalMounts guard ───────────────────────────────────────────────────────────────────────────────

    /// <summary>The container label naming the worker process that started the container (the startup sweep reads it).</summary>
    public const string WorkerLabel = "aiboard.worker";

    /// <summary>This process's worker id (V43), set once at startup by agent and polling workers; null elsewhere (tests, tools): no label.</summary>
    public static Guid? WorkerId { get; set; }

    /// <summary>The database password file the worker resolved (<c>Database:PasswordFile</c> or the variable), set once at startup, so the mount guard also protects its folder. Holds a path, never the value.</summary>
    internal static string? ProtectedFile { get; set; }

    /// <summary>Throws when an operator mount breaks the rules (see <see cref="MountProblem"/>).</summary>
    public static void ValidateAdditionalMounts(DockerAgentOptionsBase o, string? userProfile = null)
    {
        foreach (var (label, mount) in o.AdditionalMounts)
        {
            if (MountProblem(mount.HostPath, mount.ContainerPath, mount.ReadOnly, userProfile) is { } problem)
                throw new InvalidOperationException($"AdditionalMounts '{label}': {problem}");
        }
    }

    /// <summary>
    /// Why an operator mount is refused, or null. Rules: read-only is required; the host path may not be, contain or
    /// sit under /var/run, /run, any docker.sock*, the Docker engine named pipe, or the user profile's .aiboard,
    /// .claude, .codex or .ssh; the container path may not name a Docker socket.
    /// </summary>
    public static string? MountProblem(string hostPath, string containerPath, bool readOnly, string? userProfile = null, string? protectedFile = null)
    {
        if (string.IsNullOrWhiteSpace(hostPath) || string.IsNullOrWhiteSpace(containerPath)) return null; // skipped later as incomplete
        if (!readOnly)
            return "operator mounts must be read-only (set ReadOnly: true). Agents may write only to the worktree, tmpfs and per-run credential mounts.";

        var raw = hostPath.Trim().Replace('\\', '/');
        if (raw.Contains("docker.sock", StringComparison.OrdinalIgnoreCase) || raw.Contains("pipe/docker_engine", StringComparison.OrdinalIgnoreCase))
            return $"'{hostPath}' is a Docker socket or pipe; agents never get Docker control.";
        if (containerPath.Replace('\\', '/').Contains("docker.sock", StringComparison.OrdinalIgnoreCase))
            return $"container path '{containerPath}' names a Docker socket.";

        var forms = Forms(hostPath, out var problem);
        if (problem is not null) return $"'{hostPath}' {problem}";

        var profile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var forbidden = new List<string> { "/var/run", "/run", "/var/lib/docker" };
        if (!string.IsNullOrWhiteSpace(profile))
        {
            foreach (var p in Forms(profile, out _))
                foreach (var dir in new[] { ".aiboard", ".claude", ".codex", ".ssh" })
                    forbidden.Add($"{p}/{dir}");
        }
        // The database password file, when AIBOARD_DB_PASSWORD_FILE puts it outside ~/.aiboard: its folder is off limits too.
        // The file may be named by the argument, the resolved Database:PasswordFile (set at startup) or the variable.
        // The message never names this folder, so nothing derived from it reaches a log.
        var protectedDirs = new List<string>();
        // The folders of the other owner secret files (Claude token file, gateway key file) when their variables or the
        // test seams put them outside ~/.aiboard (A4).
        foreach (var file in new[]
                 {
                     protectedFile, ProtectedFile, Environment.GetEnvironmentVariable(TaskBoard.Board.DatabaseConnection.FileVariable),
                     Environment.GetEnvironmentVariable(ClaudeTokenFile.PathVariable),
                     Environment.GetEnvironmentVariable(ModelGatewayKey.PathVariable),
                     Environment.GetEnvironmentVariable(ToolsKey.PathVariable),
                     Environment.GetEnvironmentVariable("AIBOARD_WEB_READER_KEY_FILE"), // the reader key: only scripts and compose read it
                 })
        {
            if (string.IsNullOrWhiteSpace(file)) continue;
            try
            {
                if (Path.GetDirectoryName(Path.GetFullPath(file)) is { Length: > 0 } dir)
                    protectedDirs.AddRange(Forms(dir, out _));
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        foreach (var form in forms)
        {
            if (form.Contains("docker.sock", StringComparison.OrdinalIgnoreCase))
                return $"'{hostPath}' is a Docker socket; agents never get Docker control.";
            foreach (var f in forbidden)
            {
                if (Overlaps(form, f))
                    return $"'{hostPath}' is, contains or sits under '{f}', which agents must not see.";
            }
            if (protectedDirs.Any(d => Overlaps(form, d)))
                return $"'{hostPath}' is, contains or sits under the folder of an owner secret file (database password, Claude token, gateway key), which agents must not see.";
        }
        return null;
    }

    /// <summary>
    /// The comparable forms of a host path: normalised (backslashes to slashes, <c>\\?\</c> stripped, <c>.</c> segments
    /// dropped, trailing dots and spaces removed per segment); the same with <c>/c/</c>, <c>//c/</c>, <c>/mnt/c/</c>,
    /// <c>/host_mnt/c/</c> folded to <c>C:/</c>; and, when the path exists and goes through a symlink or junction,
    /// the resolved target. <paramref name="problem"/> is set (and the list empty) for a path that is not absolute,
    /// contains a <c>..</c> segment, or is not a path at all (a Docker named volume).
    /// </summary>
    internal static IReadOnlyList<string> Forms(string path, out string? problem)
    {
        problem = null;
        var s = path.Trim().Replace('\\', '/');
        if (s.StartsWith("//?/", StringComparison.Ordinal)) s = s[4..];
        var drive = Regex.IsMatch(s, @"^[A-Za-z]:(/|$)");
        if (!drive && !s.StartsWith('/'))
        {
            problem = Regex.IsMatch(s, @"^[A-Za-z0-9][A-Za-z0-9_.-]*$")
                ? "is not a path: Docker named volumes are not allowed as operator mounts (use an absolute host path)."
                : "is not an absolute path.";
            return [];
        }

        var segments = new List<string>();
        foreach (var seg in s.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var t = seg.TrimEnd('.', ' ');
            if (seg.TrimEnd(' ') == ".." || (t.Length == 0 && seg.Contains("..", StringComparison.Ordinal)))
            {
                problem = "contains a '..' segment.";
                return [];
            }
            if (t.Length == 0 || seg == ".") continue;
            segments.Add(t);
        }

        var forms = new List<string>();
        void Add(string f) { if (!forms.Contains(f, StringComparer.OrdinalIgnoreCase)) forms.Add(f); }

        if (drive)
        {
            var rest = segments.Skip(1); // segments[0] is "C:"
            Add($"{char.ToUpperInvariant(segments[0][0])}:/{string.Join('/', rest)}".TrimEnd('/'));
        }
        else
        {
            Add("/" + string.Join('/', segments));
            // /c/..., /mnt/c/..., /host_mnt/c/... name the C: drive.
            var i = segments.Count > 0 && (segments[0].Equals("mnt", StringComparison.OrdinalIgnoreCase)
                                           || segments[0].Equals("host_mnt", StringComparison.OrdinalIgnoreCase)) ? 1 : 0;
            if (segments.Count > i && segments[i].Length == 1 && char.IsLetter(segments[i][0]))
                Add($"{char.ToUpperInvariant(segments[i][0])}:/{string.Join('/', segments.Skip(i + 1))}".TrimEnd('/'));
        }

        // Links and junctions, when the path exists on this machine.
        foreach (var f in forms.ToArray())
        {
            if (ResolveLinks(f) is { } resolved)
                foreach (var r in Forms(resolved, out var rp).Take(rp is null ? 2 : 0)) Add(r);
        }
        return forms;
    }

    private static string? ResolveLinks(string path)
    {
        try
        {
            if (!Path.IsPathRooted(path)) return null;
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full) ?? "";
            var cur = root;
            var traversed = false;
            foreach (var seg in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                cur = Path.Combine(cur, seg);
                FileSystemInfo? fi = Directory.Exists(cur) ? new DirectoryInfo(cur) : File.Exists(cur) ? new FileInfo(cur) : null;
                if (fi?.LinkTarget is not null && fi.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                {
                    cur = target.FullName;
                    traversed = true;
                }
            }
            return traversed ? cur : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool Overlaps(string host, string forbidden)
    {
        var cmp = StringComparison.OrdinalIgnoreCase;
        if (host.Equals(forbidden, cmp)) return true;
        if (host.StartsWith(forbidden + "/", cmp)) return true;     // host is under forbidden
        var ancestor = host == "/" ? "/" : host + "/";
        return forbidden.StartsWith(ancestor, cmp);                 // host contains forbidden
    }
}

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
    /// <summary>Internal Docker network (no route out). Created by docker-compose.yml.</summary>
    public const string AgentsNetwork = "aiboard-agents";

    /// <summary>Container name of the egress proxy (docker-compose.yml, scripts/egress-proxy.ps1).</summary>
    public const string ProxyContainer = "aiboard-egress-proxy";

    /// <summary>Proxy address as agents see it (the compose service name resolves on <see cref="AgentsNetwork"/>).</summary>
    public const string ProxyUrl = "http://egress-proxy:3128";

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

    /// <summary>The <c>docker run</c> flags of the profile, in the order they must appear.</summary>
    public static IReadOnlyList<string> Build(DockerAgentOptionsBase o, AgentKind kind)
    {
        var problems = LimitProblems(o);
        if (problems.Count > 0)
            throw new InvalidOperationException(string.Join(" ", problems));

        var (uid, gid) = ResolveIds(o);
        var owner = $"uid={uid.ToString(CultureInfo.InvariantCulture)},gid={gid.ToString(CultureInfo.InvariantCulture)}";
        var args = new List<string>
        {
            "--network", AgentsNetwork,
            "--dns", DeadDns,
            "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges",
            "--read-only",
            "--tmpfs", $"/tmp:rw,exec,nosuid,nodev,size={o.TmpSize}",
            "--tmpfs", $"{HomeDir}:rw,exec,nosuid,nodev,size={o.HomeSize},{owner}",
        };
        if (kind == AgentKind.Codex)
            args.AddRange(["--tmpfs", $"{HomeDir}/.codex:rw,nosuid,nodev,size={CodexHomeSize},{owner}"]);

        args.AddRange([
            "--pids-limit", o.PidsLimit.ToString(CultureInfo.InvariantCulture),
            "--memory", o.MemoryLimit,
            "--cpus", o.CpuLimit,
        ]);

        foreach (var name in new[] { "HTTPS_PROXY", "HTTP_PROXY", "https_proxy", "http_proxy" })
            args.AddRange(["-e", $"{name}={ProxyUrl}"]);
        foreach (var name in new[] { "NO_PROXY", "no_proxy" })
            args.AddRange(["-e", $"{name}=localhost,127.0.0.1"]);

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
    public static string? MountProblem(string hostPath, string containerPath, bool readOnly, string? userProfile = null)
    {
        if (string.IsNullOrWhiteSpace(hostPath) || string.IsNullOrWhiteSpace(containerPath)) return null; // skipped later as incomplete
        if (!readOnly)
            return "operator mounts must be read-only (set ReadOnly: true). Agents may write only to the worktree, tmpfs and per-run credential mounts.";

        var host = Normalize(hostPath);
        if (host.Contains("docker.sock", StringComparison.OrdinalIgnoreCase) || host.Contains("pipe/docker_engine", StringComparison.OrdinalIgnoreCase))
            return $"'{hostPath}' is a Docker socket or pipe; agents never get Docker control.";
        if (Normalize(containerPath).Contains("docker.sock", StringComparison.OrdinalIgnoreCase))
            return $"container path '{containerPath}' names a Docker socket.";

        var profile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var forbidden = new List<string> { "/var/run", "/run" };
        if (!string.IsNullOrWhiteSpace(profile))
        {
            var p = Normalize(profile);
            foreach (var dir in new[] { ".aiboard", ".claude", ".codex", ".ssh" })
                forbidden.Add($"{p}/{dir}");
        }
        foreach (var f in forbidden)
        {
            if (Overlaps(host, f))
                return $"'{hostPath}' is, contains or sits under '{f}', which agents must not see.";
        }
        return null;
    }

    private static string Normalize(string path)
    {
        var s = path.Trim().Replace('\\', '/');
        while (s.Contains("//", StringComparison.Ordinal)) s = s.Replace("//", "/", StringComparison.Ordinal);
        if (s.Length > 1) s = s.TrimEnd('/');
        return s;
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

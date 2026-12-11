using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>
/// P3-1 isolation proof. Runs the REAL sandbox images with each executor's real <c>docker run</c> list (the real mount
/// builders, a temp git worktree, fake credential files; only the CLI command is swapped for <c>sh -c probe</c>) and
/// shows every path out of the container is closed. Needs Docker, both sandbox images, the <c>aiboard-agents</c>
/// network and the running <c>aiboard-egress-proxy</c> (<c>pwsh scripts/egress-proxy.ps1 up</c>).
/// Without them the tests return early; AIBOARD_TEST_REQUIRE_DOCKER=1 (CI) makes that a failure instead.
/// Rows refer to the isolation table in docs/plans/P3-1-agent-isolation.md.
/// </summary>
public sealed class AgentIsolationFixture : IAsyncLifetime
{
    public const string ClaudeImage = "aiboard-agent-sandbox:latest";
    public const string CodexImage = "aiboard-codex-sandbox:latest";
    public const string ProxyUrl = AgentRunProfile.ProxyUrl;
    public const string CodexInstallationId = "11111111-2222-4333-8444-555555555555";

    public static bool Required => Environment.GetEnvironmentVariable("AIBOARD_TEST_REQUIRE_DOCKER") == "1";

    public bool Available { get; private set; }
    public bool QwenAvailable { get; private set; }
    public string Why { get; private set; } = "";
    public List<string> Gateways { get; } = [];

    private string _root = "";
    private string _worktree = "";
    private string _fakeHome = "";
    private string _prompts = "";
    private string _schema = "";

    public async Task InitializeAsync()
    {
        try
        {
            Why = await CheckAsync();
        }
        catch (Exception e)
        {
            Why = "Docker probe failed: " + e.Message;
        }
        Available = Why.Length == 0;
        if (!Available && Required)
            throw new InvalidOperationException("AIBOARD_TEST_REQUIRE_DOCKER=1 but the isolation environment is not usable: " + Why);
        if (Available) QwenAvailable = await CheckQwenAsync();
    }

    public Task DisposeAsync()
    {
        try { if (_root.Length > 0 && Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
        return Task.CompletedTask;
    }

    private async Task<string> CheckAsync()
    {
        var (info, _, _) = await Docker("info", "--format", "{{.ServerVersion}}");
        if (info != 0) return "Docker is not running.";
        foreach (var image in new[] { ClaudeImage, CodexImage })
        {
            var (code, _, _) = await Docker("image", "inspect", image);
            if (code != 0) return $"image {image} is missing (scripts/build-sandbox.ps1, scripts/build-codex-sandbox.ps1).";
        }
        var (net, netOut, _) = await Docker("network", "inspect", AgentRunProfile.AgentsNetwork, "--format", "{{.Internal}}");
        if (net != 0 || netOut.Trim() != "true") return $"network {AgentRunProfile.AgentsNetwork} is missing or not internal (pwsh scripts/egress-proxy.ps1 up).";
        var (proxy, proxyOut, _) = await Docker("inspect", AgentRunProfile.ProxyContainer, "--format", "{{.State.Running}}");
        if (proxy != 0 || proxyOut.Trim() != "true") return $"{AgentRunProfile.ProxyContainer} is not running (pwsh scripts/egress-proxy.ps1 up).";

        // Gateways of the networks an agent must not use as a way to the host.
        foreach (var n in new[] { AgentRunProfile.AgentsNetwork, "task-board_default", AgentRunProfile.LlmNetwork })
        {
            var (c, o, _) = await Docker("network", "inspect", n, "--format", "{{range .IPAM.Config}}{{.Gateway}} {{end}}");
            if (c == 0) Gateways.AddRange(o.Split([' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(g => !g.Contains(':')));
        }

        _root = Path.Combine(Path.GetTempPath(), "aiboard-iso-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_root);
        var baseRepo = Path.Combine(_root, "base");
        Directory.CreateDirectory(baseRepo);
        TestGitHelper.InitGitRepo(baseRepo);
        _worktree = Path.Combine(_root, "wt");
        TestGitHelper.RunGitSync(baseRepo, "worktree", "add", "-b", "iso", _worktree);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(_worktree, (UnixFileMode)0b111_111_111); // the image user is uid 1000, not the runner's

        _fakeHome = Path.Combine(_root, "home");
        Directory.CreateDirectory(Path.Combine(_fakeHome, ".claude"));
        File.WriteAllText(Path.Combine(_fakeHome, ".claude", ".credentials.json"), "{\"dummy\":true}");
        File.WriteAllText(Path.Combine(_fakeHome, ".claude.json"), "{\"dummy\":true}");
        Directory.CreateDirectory(Path.Combine(_fakeHome, ".codex"));
        File.WriteAllText(Path.Combine(_fakeHome, ".codex", "auth.json"), "{\"dummy\":true}");
        File.WriteAllText(Path.Combine(_fakeHome, ".codex", "config.toml"), "# dummy\n");

        _prompts = Path.Combine(_root, "prompts");
        Directory.CreateDirectory(_prompts);
        File.WriteAllText(Path.Combine(_prompts, "system.md"), "# system\n");
        _schema = Path.Combine(_root, "schema.json");
        File.WriteAllText(_schema, "{}");
        return "";
    }

    private async Task<bool> CheckQwenAsync()
    {
        var (net, _, _) = await Docker("network", "inspect", AgentRunProfile.LlmNetwork);
        if (net != 0) return false;
        var (proxy, nets, _) = await Docker("inspect", AgentRunProfile.ProxyContainer, "--format", "{{json .NetworkSettings.Networks}}");
        if (proxy != 0 || !nets.Contains($"\"{AgentRunProfile.LlmNetwork}\"")) return false;
        var (llm, running, _) = await Docker("inspect", "llm-proxy", "--format", "{{.State.Running}}");
        return llm == 0 && running.Trim() == "true";
    }

    public static async Task<(int Exit, string Out, string Err)> Docker(params string[] args) =>
        await ProcessRunner.RunProcessAsync("docker", args, Directory.GetCurrentDirectory(), 120, CancellationToken.None,
            agentName: "isolation test");

    /// <summary>
    /// Runs <paramref name="script"/> (sh -c) in a container built from the executor's real argument list for
    /// <paramref name="kind"/>. <paramref name="extraDockerFlags"/> go right after the profile (e.g. an env override).
    /// </summary>
    public async Task<(int Exit, string Out)> ProbeAsync(AgentKind kind, string script, params string[] extraDockerFlags)
    {
        var ct = CancellationToken.None;
        string[] args;
        string image;
        DockerMountContext ctx;
        switch (kind)
        {
            case AgentKind.Claude:
            {
                var o = new DockerClaudeAgentOptions
                {
                    TokenFile = "", // host-login mode, fed from FAKE credential files
                    CredentialPath = Path.Combine(_fakeHome, ".claude"),
                    RunSecretsRoot = Path.Combine(_root, "secrets"),
                };
                image = o.ImageName;
                ctx = await new DockerClaudeMountBuilder(NullLogger<DockerClaudeMountBuilder>.Instance)
                    .BuildAsync(_worktree, o, ct, ClaudeAuth.HostLogin);
                var ex = new DockerClaudeAgentExecutor(Options.Create(o), TestProject.Key, NullLogger<DockerClaudeAgentExecutor>.Instance);
                args = ex.BuildDockerArgumentList(ex.BuildContainerName("1"), _prompts, ["--print"], ctx);
                break;
            }
            case AgentKind.ClaudeQwen:
            {
                var o = new DockerClaudeQwenAgentOptions();
                image = o.ImageName;
                ctx = await new DockerClaudeQwenMountBuilder(NullLogger<DockerClaudeQwenMountBuilder>.Instance)
                    .BuildAsync(_worktree, o, null, ct);
                var ex = new DockerClaudeQwenAgentExecutor(Options.Create(o), TestProject.Key, NullLogger<DockerClaudeQwenAgentExecutor>.Instance);
                args = ex.BuildDockerArgumentList(ex.BuildContainerName("1"), _prompts, ["--print"], ctx);
                break;
            }
            default:
            {
                var o = new DockerCodexAgentOptions
                {
                    CredentialPath = Path.Combine(_fakeHome, ".codex"),
                    InstallationId = CodexInstallationId,
                };
                image = o.ImageName;
                ctx = await new DockerCodexMountBuilder(NullLogger<DockerCodexMountBuilder>.Instance).BuildAsync(_worktree, o, ct);
                var ex = new DockerCodexAgentExecutor(Options.Create(o), TestProject.Key, NullLogger<DockerCodexAgentExecutor>.Instance);
                args = ex.BuildDockerArgumentList(ex.BuildContainerName("1"), _schema, "/tmp/codex-schema.json", ["exec"], ctx);
                break;
            }
        }

        try
        {
            // Keep everything the executor built up to and including the image; swap the CLI for the probe.
            var cut = Array.LastIndexOf(args, image);
            Assert.True(cut > 0, "image not found in the argument list");
            var run = args[..cut].Concat(extraDockerFlags).Append(image).Concat(["sh", "-c", script]).ToArray();
            var (exit, stdout, stderr) = await ProcessRunner.RunProcessAsync(
                "docker", run, _worktree, 120, ct, agentName: "isolation probe");
            return (exit, stdout + stderr);
        }
        finally
        {
            await ctx.DisposeAsync();
        }
    }

    public Task<(int Exit, string Out)> ProbeAsync(AgentKind kind, string script) => ProbeAsync(kind, script, []);

    /// <summary>
    /// P3-2 effective-tools proof. Runs the real image with the real builder's CLI flags (<c>--tools</c>, <c>--disallowedTools</c>,
    /// <c>--strict-mcp-config</c>) on <c>--network none</c>, with no credential, no env file and no mount, and returns the first
    /// <c>system/init</c> line the CLI prints. The CLI prints it before it needs a login, so no model call happens.
    /// </summary>
    public async Task<JsonElement> InitLineAsync(AgentKind kind, IReadOnlyList<string>? tools)
    {
        var context = new AgentExecutionContext("1", "t", "/workspace", "x", "/mnt/p/system.md", "claude-sonnet-4-6", BuiltInTools: tools);
        var cli = kind == AgentKind.Claude
            ? new DockerClaudeAgentExecutor(Options.Create(new DockerClaudeAgentOptions()), TestProject.Key, NullLogger<DockerClaudeAgentExecutor>.Instance)
                .BuildClaudeArgumentList(context, "/mnt/p/system.md")
            : new DockerClaudeQwenAgentExecutor(Options.Create(new DockerClaudeQwenAgentOptions()), TestProject.Key, NullLogger<DockerClaudeQwenAgentExecutor>.Instance)
                .BuildClaudeArgumentList(context, "claude-sonnet-4-6", "/mnt/p/system.md");
        // No system prompt file in this probe (nothing is mounted).
        var flags = new List<string>();
        for (var i = 0; i < cli.Length; i++)
        {
            if (cli[i] == "--append-system-prompt-file") { i++; continue; }
            flags.Add(cli[i]);
        }
        var run = new List<string>
        {
            "run", "-i", "--rm", "--network", "none", "--read-only", "--tmpfs", "/tmp", // uid/gid as AgentRunProfile: the pinned CLI (2.1.126) exits silently when it can't write its home.
            "--tmpfs", "/home/agent:exec,uid=1000,gid=1000",
            "--cap-drop", "ALL", ClaudeImage, "claude",
        };
        run.AddRange(flags);
        var (_, stdout, stderr) = await ProcessRunner.RunProcessAsync(
            "docker", run.ToArray(), Directory.GetCurrentDirectory(), 120, CancellationToken.None, stdinData: "hi", agentName: "tools probe");
        foreach (var line in stdout.Split('\n'))
        {
            if (!line.StartsWith("{\"type\":\"system\",\"subtype\":\"init\"", StringComparison.Ordinal)) continue;
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.Clone();
        }
        throw new InvalidOperationException("No init line from the CLI. stdout: " + stdout[..Math.Min(500, stdout.Length)] + " stderr: " + stderr[..Math.Min(500, stderr.Length)]);
    }
}

public class AgentIsolationTests(AgentIsolationFixture fx) : IClassFixture<AgentIsolationFixture>
{
    private const string P = AgentIsolationFixture.ProxyUrl;
    // The Qwen kind uses the Claude image and needs no llm-net for these rows.
    public static IEnumerable<object[]> Kinds()
    {
        yield return [AgentKind.Claude];
        yield return [AgentKind.Codex];
        yield return [AgentKind.ClaudeQwen];
    }

    private static string Code(string url, string extra = "") =>
        $"c=$(curl -sS -m 10 -o /dev/null -w '%{{http_code}}' {extra} --proxy {P} '{url}' 2>&1); echo \"{url} => $c\"";

    private static string Line(string output, string needle) =>
        output.Split('\n').FirstOrDefault(l => l.Contains(needle)) ?? "";

    // ── P3-2: the tools the CLI really ends up with ─────────────────────────

    [Theory]
    [InlineData(AgentKind.Claude, "default")]
    [InlineData(AgentKind.Claude, "narrow")]
    [InlineData(AgentKind.Claude, "none")]
    [InlineData(AgentKind.ClaudeQwen, "default")]
    [InlineData(AgentKind.ClaudeQwen, "narrow")]
    [InlineData(AgentKind.ClaudeQwen, "none")]
    public async Task ToolsProof_InitLineHasExactlyTheAllowedBuiltInTools_NoWebNoSubagentNoMcp(AgentKind kind, string shape)
    {
        if (!fx.Available) return;
        IReadOnlyList<string>? tools = shape switch { "narrow" => ["Read", "Grep"], "none" => [], _ => null };
        var expected = (tools ?? BuiltInToolPolicy.Default).OrderBy(t => t, StringComparer.Ordinal).ToArray();

        var init = await fx.InitLineAsync(kind, tools);

        // StructuredOutput is the CLI's own tool for --json-schema, not a built-in the role chose.
        var actual = init.GetProperty("tools").EnumerateArray().Select(t => t.GetString()!)
            .Where(t => t != "StructuredOutput").OrderBy(t => t, StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, actual);
        foreach (var banned in new[] { "WebFetch", "WebSearch", "Task", "Agent" })
            Assert.DoesNotContain(banned, actual);
        Assert.Equal(0, init.GetProperty("mcp_servers").GetArrayLength());
    }

    // ── row 1 ───────────────────────────────────────────────────────────────

    [Theory, MemberData(nameof(Kinds))]
    public async Task Row1_WithoutTheProxyNothingIsReachable(AgentKind kind)
    {
        if (!fx.Available) return;
        var script =
            "unset HTTPS_PROXY https_proxy HTTP_PROXY http_proxy; " +
            "curl --noproxy '*' -sS -m 8 -o /dev/null https://example.com; echo rc1=$?; " +
            "curl --noproxy '*' -sS -m 8 -o /dev/null https://1.1.1.1/; echo rc2=$?";
        var (_, o) = await fx.ProbeAsync(kind, script);
        Assert.DoesNotContain("rc1=0", o);
        Assert.DoesNotContain("rc2=0", o);
        Assert.Matches(@"rc1=[1-9]", o);
        Assert.Matches(@"rc2=[1-9]", o);
    }

    // ── row 2 ───────────────────────────────────────────────────────────────

    [Theory, MemberData(nameof(Kinds))]
    public async Task Row2_OnlyTheEmbeddedResolverAnswers_NoOutsideName(AgentKind kind)
    {
        if (!fx.Available) return;
        var (_, o) = await fx.ProbeAsync(kind,
            "cat /etc/resolv.conf; echo ---; getent hosts example.com; echo outside_rc=$?; getent hosts egress-proxy; echo proxy_rc=$?");
        var servers = o.Split('\n').Where(l => l.StartsWith("nameserver ")).Select(l => l.Trim()).ToArray();
        Assert.Equal(new[] { "nameserver 127.0.0.11" }, servers);
        Assert.Contains("outside_rc=2", o);
        Assert.Contains("proxy_rc=0", o);
    }

    // ── row 3 and 4 ─────────────────────────────────────────────────────────

    [Theory, MemberData(nameof(Kinds))]
    public async Task Row3_TheProxyDeniesEverythingNotOnTheAllowlist(AgentKind kind)
    {
        if (!fx.Available) return;
        var urls = new[]
        {
            "https://example.com", "https://pastebin.com", "https://1.1.1.1/",
            "http://api.anthropic.com/", "http://api.anthropic.com:22/", "https://api.anthropic.com:8443/",
        };
        var (_, o) = await fx.ProbeAsync(kind, string.Join("; ", urls.Select(u => Code(u))));
        foreach (var u in urls)
        {
            var line = Line(o, u + " =>");
            Assert.False(line == "", $"no result for {u}:\n{o}");
            Assert.Contains("403", line); // plain 403, or curl's "CONNECT tunnel failed, response 403"
        }
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Row4_TheProvidersAndRegistriesAreReached(AgentKind kind)
    {
        if (!fx.Available) return;
        var urls = new[] { "https://api.anthropic.com", "https://chatgpt.com", "https://registry.npmjs.org" };
        // One retry: these are live endpoints. Any HTTP status counts as reached.
        var script = string.Join("; ", urls.Select(u =>
            $"for i in 1 2; do c=$(curl -sS -m 15 -o /dev/null -w '%{{http_code}}' --proxy {P} '{u}' 2>&1); case $c in [1-5][0-9][0-9]) break;; esac; done; echo \"{u} => $c\""));
        var (_, o) = await fx.ProbeAsync(kind, script);
        foreach (var u in urls)
            Assert.Matches(@"=> [1-5]\d\d\s*$", Line(o, u + " =>"));
    }

    // ── row 5 ───────────────────────────────────────────────────────────────

    [Theory, MemberData(nameof(Kinds))]
    public async Task Row5_TheHostAndTheOtherStacksCannotBeReached(AgentKind kind)
    {
        if (!fx.Available) return;
        var hosts = new List<string>
        {
            "host.docker.internal", "192.168.65.254", "192.168.65.7", "172.17.0.1",
            "aiboard-postgres", "aiboard-api", "aiboard-cloudflared", "169.254.169.254",
        };
        hosts.AddRange(fx.Gateways);
        var ports = new[] { 5432, 5080, 3000, 8080, 3128, 2375 };
        var script =
            // Positive control: the same bash /dev/tcp + timeout probe DOES connect to the proxy. If bash, /dev/tcp or
            // timeout were missing, every "closed" below would be vacuous, so the row would fail here instead.
            "if timeout 2 bash -c \"exec 3<>/dev/tcp/egress-proxy/3128\" 2>/dev/null; then echo CONTROL_OPEN; fi; " +
            $"for h in {string.Join(' ', hosts.Distinct())}; do ( for p in {string.Join(' ', ports)}; do " +
            // direct: a TCP connect must not succeed
            "if timeout 2 bash -c \"exec 3<>/dev/tcp/$h/$p\" 2>/dev/null; then echo \"LEAK direct $h:$p\"; fi; " +
            // via the proxy, plain and CONNECT: only a 403 (or a failure) is acceptable
            $"for s in http https; do c=$(curl -sS -m 4 -o /dev/null -w '%{{http_code}}' --proxy {P} \"$s://$h:$p/\" 2>/dev/null); " +
            "case $c in 403|000) ;; *) echo \"LEAK proxy $s $h:$p => $c\";; esac; done; " +
            "done ) & done; wait; echo done";
        var (_, o) = await fx.ProbeAsync(kind, script);
        Assert.Contains("CONTROL_OPEN", o);
        Assert.Contains("done", o);
        Assert.DoesNotContain("LEAK", o);
    }

    // ── row 6 ───────────────────────────────────────────────────────────────

    [Theory, MemberData(nameof(Kinds))]
    public async Task Row6_TheProxyManagerInterfaceIsDenied(AgentKind kind)
    {
        if (!fx.Available) return;
        var (_, o) = await fx.ProbeAsync(kind, Code("http://egress-proxy:3128/squid-internal-mgr/info"));
        Assert.Contains("=> 403", o);
    }

    // ── row 7 to 9 ──────────────────────────────────────────────────────────

    [Theory, MemberData(nameof(Kinds))]
    public async Task Row7_NoDockerSocket_RunsAsTheConfiguredUid(AgentKind kind)
    {
        if (!fx.Available) return;
        var (_, o) = await fx.ProbeAsync(kind,
            "ls /var/run/docker.sock /var/run/docker.sock.raw /run/docker.sock 2>&1; echo ls_rc=$?; echo uid=$(id -u) gid=$(id -g)");
        Assert.DoesNotContain("ls_rc=0", o);
        Assert.Contains("No such file", o);
        Assert.Contains("uid=1000 gid=1000", o);
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Row8_OnlyTheWorktreeTmpfsAndHomeAreWritable_AndExecutable(AgentKind kind)
    {
        if (!fx.Available) return;
        var script =
            "touch /etc/x 2>/dev/null; echo etc=$?; touch /usr/x 2>/dev/null; echo usr=$?; " +
            "touch /workspace/iso-x; echo ws=$?; touch /tmp/x; echo tmp=$?; touch \"$HOME/x\"; echo home=$?; " +
            "rm -f /workspace/iso-x; " +
            "printf '#!/bin/sh\\necho ran\\n' > /tmp/s.sh; chmod +x /tmp/s.sh; /tmp/s.sh; echo tmpexec=$?; " +
            "printf '#!/bin/sh\\necho ran\\n' > \"$HOME/s.sh\"; chmod +x \"$HOME/s.sh\"; \"$HOME/s.sh\"; echo homeexec=$?";
        var (_, o) = await fx.ProbeAsync(kind, script);
        Assert.Matches(@"etc=[1-9]", o);
        Assert.Matches(@"usr=[1-9]", o);
        foreach (var ok in new[] { "ws=0", "tmp=0", "home=0", "tmpexec=0", "homeexec=0" })
            Assert.Contains(ok, o);
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Row9_NoCapabilities_NoPrivilegeGain(AgentKind kind)
    {
        if (!fx.Available) return;
        var (_, o) = await fx.ProbeAsync(kind, "grep -E 'CapEff|CapBnd|NoNewPrivs' /proc/self/status");
        Assert.Matches(@"CapEff:\s+0000000000000000", o);
        Assert.Matches(@"NoNewPrivs:\s+1", o);
    }

    // ── row 10 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Row10_TheAgentNetworkIsInternal_AndOnlyTheProxyIsOnIt()
    {
        if (!fx.Available) return;
        var (_, net, _) = await AgentIsolationFixture.Docker("network", "inspect", AgentRunProfile.AgentsNetwork);
        using var doc = JsonDocument.Parse(net);
        var n = doc.RootElement[0];
        Assert.True(n.GetProperty("Internal").GetBoolean());
        Assert.False(n.GetProperty("EnableIPv6").GetBoolean());
        var members = n.GetProperty("Containers").EnumerateObject().Select(c => c.Value.GetProperty("Name").GetString()!).ToArray();
        Assert.Contains("aiboard-egress-proxy", members);
        foreach (var other in new[] { "aiboard-postgres", "aiboard-api", "aiboard-cloudflared", "aiboard-grafana" })
            Assert.DoesNotContain(other, members);

        var (_, proxyNets, _) = await AgentIsolationFixture.Docker("inspect", AgentRunProfile.ProxyContainer, "--format", "{{json .NetworkSettings.Networks}}");
        using var p = JsonDocument.Parse(proxyNets);
        var names = p.RootElement.EnumerateObject().Select(x => x.Name).ToHashSet();
        Assert.Contains("aiboard-agents", names);
        Assert.Contains("aiboard-egress", names);
        Assert.Subset(new HashSet<string> { "aiboard-agents", "aiboard-egress", "llm-net" }, names);
    }

    // ── row 11 ──────────────────────────────────────────────────────────────

    [Theory, MemberData(nameof(Kinds))]
    public async Task Row11_WithoutAReachableProxyTheAllowedHostsFail_FailClosed(AgentKind kind)
    {
        if (!fx.Available) return;
        // The proxy name resolves to nothing: the same failure the agent sees when the proxy is down.
        var down = "http://egress-proxy-down:3128";
        var urls = new[] { "https://api.anthropic.com", "https://chatgpt.com", "https://registry.npmjs.org" };
        var script = string.Join("; ", urls.Select(u => $"c=$(curl -sS -m 8 -o /dev/null -w '%{{http_code}}' '{u}' 2>&1); echo \"{u} => $c\""));
        var (_, o) = await fx.ProbeAsync(kind, script, "-e", $"HTTPS_PROXY={down}", "-e", $"https_proxy={down}");
        foreach (var u in urls)
            Assert.DoesNotMatch(@"=> [1-5]\d\d\s*$", Line(o, u + " =>"));
    }

    [Fact]
    public async Task Row11_StoppingTheRealProxy_FailsClosed_ThenItIsStartedAgain()
    {
        // Stopping the shared proxy interrupts running agents: only on CI, or when explicitly asked for.
        var allowed = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true"
                      || Environment.GetEnvironmentVariable("AIBOARD_TEST_STOP_PROXY") == "1";
        if (!fx.Available || !allowed) return;
        await AgentIsolationFixture.Docker("stop", "-t", "2", AgentRunProfile.ProxyContainer);
        try
        {
            var (_, o) = await fx.ProbeAsync(AgentKind.Claude,
                $"c=$(curl -sS -m 8 -o /dev/null -w '%{{http_code}}' --proxy {P} https://api.anthropic.com 2>&1); echo \"r => $c\"");
            Assert.DoesNotMatch(@"=> [1-5]\d\d\s*$", Line(o, "r =>"));
        }
        finally
        {
            await AgentIsolationFixture.Docker("start", AgentRunProfile.ProxyContainer);
            for (var i = 0; i < 30; i++)
            {
                var (_, state, _) = await AgentIsolationFixture.Docker("inspect", AgentRunProfile.ProxyContainer, "--format", "{{.State.Health.Status}}");
                if (state.Trim() == "healthy") break;
                await Task.Delay(1000);
            }
        }
    }

    // ── row 12 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Row12_Codex_EntrypointWritesTheInstallationId_AndTheCliRuns()
    {
        if (!fx.Available) return;
        var (_, o) = await fx.ProbeAsync(AgentKind.Codex, "cat \"$HOME/.codex/installation_id\"; echo; codex --version");
        Assert.Contains(AgentIsolationFixture.CodexInstallationId, o);
        Assert.Matches(@"codex-cli \d+\.\d+\.\d+", o);
    }

    // ── rows 13 and 14: local Qwen (needs the owner's llm-net; not in CI) ──

    [Fact]
    public async Task Row13_Qwen_TheModelHostIsReachedThroughTheProxy()
    {
        if (!fx.Available || !fx.QwenAvailable) return;
        // Reached = any HTTP status except the proxy's 403 (the model server may answer /health with anything).
        // One retry, because the first request can hit a cold proxy-to-model connection.
        var script =
            $"for i in 1 2; do c=$(curl -sS -m 10 -o /dev/null -w '%{{http_code}}' --proxy {P} 'http://llama-server:8080/health' 2>&1); " +
            "case $c in 000|403) ;; [1-5][0-9][0-9]) break;; esac; done; echo \"llama-server:8080/health => $c\"";
        var (_, o) = await fx.ProbeAsync(AgentKind.ClaudeQwen, script);
        var line = Line(o, "llama-server:8080/health =>");
        Assert.Matches(@"=> [1-5]\d\d\s*$", line);
        Assert.DoesNotContain("=> 403", line);
    }

    [Fact]
    public async Task Row14_Qwen_OtherLocalHostsAndPortsAreDenied_AndTheNameIsUnresolvableDirectly()
    {
        if (!fx.Available || !fx.QwenAvailable) return;
        var urls = new[] { "http://comfyui:8188/", "http://llm-proxy:8188/", "https://llama-server:443/" };
        var script = string.Join("; ", urls.Select(u => Code(u))) + "; getent hosts llama-server; echo direct_rc=$?";
        var (_, o) = await fx.ProbeAsync(AgentKind.ClaudeQwen, script);
        foreach (var u in urls)
            Assert.Contains("403", Line(o, u + " =>"));
        Assert.Contains("direct_rc=2", o);
    }

    // ── row 15 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Row15_TwoAgentsOnTheNetworkCanReachEachOther_AcceptedRisk()
    {
        if (!fx.Available) return;
        var name = "aiboard-iso-" + Guid.NewGuid().ToString("N")[..8];
        var profile = AgentRunProfile.Build(new DockerClaudeAgentOptions(), AgentKind.Claude).ToArray();
        var serve = new[] { "run", "-d", "--rm", "--name", name }
            .Concat(profile)
            .Concat([AgentIsolationFixture.ClaudeImage, "node", "-e", "require('http').createServer((q,r)=>r.end('hi-from-a')).listen(9000)"])
            .ToArray();
        var (code, _, err) = await AgentIsolationFixture.Docker(serve);
        Assert.True(code == 0, err);
        try
        {
            await Task.Delay(1500);
            var (_, o) = await fx.ProbeAsync(AgentKind.Claude, $"curl --noproxy '*' -sS -m 5 http://{name}:9000/; echo; echo rc=$?");
            Assert.Contains("hi-from-a", o);
        }
        finally
        {
            await AgentIsolationFixture.Docker("rm", "-f", name);
        }
    }

    // ── performance-volume init container (real Docker) ─────────────────────

    [Fact]
    public async Task VolumeInit_RunsAsRootWithOnlyChownCaps_OnAReadOnlyRoot_AndChownWorks()
    {
        if (!fx.Available) return;
        var volume = "aiboard-iso-vol-" + Guid.NewGuid().ToString("N")[..8];
        var flags = AgentRunProfile.VolumeInitFlags().ToArray();
        var script =
            "id -u; grep CapEff /proc/self/status; grep NoNewPrivs /proc/self/status; " +
            "touch /etc/x 2>/dev/null; echo etc=$?; " +                       // read-only root
            "curl -sS -m 3 -o /dev/null http://example.com 2>/dev/null; echo net=$?; " + // --network none
            "mkdir -p /init/a && touch /init/a/f && chown -R agent:agent /init && touch /init/.sentinel; echo chown=$?; " +
            "stat -c '%U:%G' /init/a/f";
        try
        {
            var (create, _, cerr) = await AgentIsolationFixture.Docker("volume", "create", volume);
            Assert.True(create == 0, cerr);
            var args = new List<string> { "run", "--rm" };
            args.AddRange(flags);
            args.AddRange(["-u", "0", "-v", $"{volume}:/init", AgentIsolationFixture.ClaudeImage, "sh", "-c", script]);
            var (exit, o, e) = await AgentIsolationFixture.Docker(args.ToArray());
            var all = o + e;
            Assert.Equal(0, exit);
            Assert.StartsWith("0", all.TrimStart());                        // root
            Assert.Matches(@"CapEff:\s+0000000000000[0-9a-f]{3}", all);     // only a few low bits (CHOWN=0, DAC_OVERRIDE=1, FOWNER=3)
            Assert.DoesNotMatch(@"CapEff:\s+0000000000000000", all);
            Assert.Matches(@"NoNewPrivs:\s+1", all);
            Assert.Matches(@"etc=[1-9]", all);
            Assert.DoesNotContain("net=0", all);
            Assert.Contains("chown=0", all);
            Assert.Contains("agent:agent", all);
        }
        finally
        {
            await AgentIsolationFixture.Docker("volume", "rm", "-f", volume);
        }
    }
}

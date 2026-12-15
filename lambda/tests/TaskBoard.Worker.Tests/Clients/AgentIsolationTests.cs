using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskBoard.RunTokens;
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

    /// <summary>
    /// A model gateway the TEST started (never the owner's): Development mode, a test key, a dummy Claude token and
    /// <c>fake-anthropic</c> as its upstream (docs/plans/P3-b-model-gateway.md, A6), so nothing here spends a subscription.
    /// </summary>
    public bool GatewayAvailable { get; private set; }
    public string GatewayWhy { get; private set; } = "";
    public string Why { get; private set; } = "";
    public List<string> Gateways { get; } = [];

    /// <summary>The dummy "real" Claude token the test gateway forwards with; the fake upstream must see exactly this.</summary>
    public const string DummyClaudeToken = "isolation-test-real-token-0123456789";

    public string GatewayImage { get; } = Environment.GetEnvironmentVariable("AIBOARD_TEST_GW_IMAGE") ?? "aiboard-model-gw:local";
    private string _gwName = "";
    private string _fakeName = "";
    private string _gwEgressNet = "";
    private byte[] _gwKey = [];

    public string GatewayUrl => $"http://{_gwName}:8080";

    /// <summary>The test gateway's container name (never the owner's).</summary>
    public string GatewayName => _gwName;

    /// <summary>Attaches the TEST gateway to another throwaway network under the service name <c>model-gw</c>, as compose does for a slot.</summary>
    public async Task<string> ConnectGatewayAsync(string network)
    {
        var (code, _, err) = await Docker("network", "connect", "--alias", AgentRunProfile.ModelGatewayHost, network, _gwName);
        return code == 0 ? "" : $"gateway could not join {network}: {err.Trim()}";
    }

    public async Task DisconnectGatewayAsync(string network) => await Docker("network", "disconnect", "-f", network, _gwName);

    /// <summary>The squid image the compose file pins.</summary>
    public string SquidImage()
    {
        var compose = File.ReadAllText(Path.Combine(RepoRoot(), "docker-compose.yml"));
        return System.Text.RegularExpressions.Regex.Match(compose, "ubuntu/squid@sha256:[0-9a-f]{64}").Value;
    }

    /// <summary>The shipped proxy configuration directory (docker/egress-proxy), host path.</summary>
    public string ProxyConfigDir() => DockerMountBuilderBase.NormalizeHostPath(Path.Combine(RepoRoot(), "docker", "egress-proxy"));

    /// <summary>A scratch folder under the fixture's temp root.</summary>
    public string ScratchDir(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ── a throwaway squid with the shipped squid.conf and a fake local-model host (row 13) ──

    public bool RuleProxyAvailable { get; private set; }
    private string _ruleNet = "", _ruleSquid = "", _ruleHost = "";

    private async Task<string> StartRuleProxyAsync()
    {
        var compose = File.ReadAllText(Path.Combine(RepoRoot(), "docker-compose.yml"));
        var squidImage = System.Text.RegularExpressions.Regex.Match(compose, "ubuntu/squid@sha256:[0-9a-f]{64}").Value;
        if (squidImage.Length == 0) return "the squid image is not named in docker-compose.yml";

        var id = Guid.NewGuid().ToString("N")[..8];
        _ruleNet = "aiboard-test-sqnet-" + id;
        _ruleHost = "aiboard-test-llm-" + id;
        _ruleSquid = "aiboard-test-sq-" + id;
        var (net, _, netErr) = await Docker("network", "create", _ruleNet);
        if (net != 0) return "network create failed: " + netErr;

        var (host, _, hostErr) = await Docker("run", "-d", "--name", _ruleHost, "--network", _ruleNet,
            "--network-alias", "llama-server", "--network-alias", "llm-proxy", "--entrypoint", "node", ClaudeImage,
            "-e", "require('http').createServer((q,r)=>r.end('hit '+q.method+' '+q.url)).listen(8080)");
        if (host != 0) return "fake model host did not start: " + hostErr;

        var emptyOwnerDir = Path.Combine(_root, "egress-owner");
        Directory.CreateDirectory(emptyOwnerDir);
        var (sq, _, sqErr) = await Docker("run", "-d", "--name", _ruleSquid, "--network", _ruleNet, "--user", "proxy",
            "--entrypoint", "/usr/sbin/squid",
            "--tmpfs", "/run:rw,uid=13,gid=13", "--tmpfs", "/var/spool/squid:rw,uid=13,gid=13", "--tmpfs", "/var/log/squid:rw,uid=13,gid=13",
            "-v", $"{DockerMountBuilderBase.NormalizeHostPath(Path.Combine(RepoRoot(), "docker", "egress-proxy"))}:/etc/aiboard/proxy:ro",
            "-v", $"{DockerMountBuilderBase.NormalizeHostPath(emptyOwnerDir)}:/etc/aiboard/egress:ro",
            squidImage, "-f", "/etc/aiboard/proxy/squid.conf", "-NYC");
        if (sq != 0) return "squid did not start: " + sqErr;

        for (var i = 0; i < 30; i++)
        {
            var (code, _) = await RuleProbeAsync("GET", "http://llama-server:8080/health");
            if (code == "403") return "";
            await Task.Delay(1000);
        }
        return "the throwaway squid never answered.";
    }

    /// <summary>One request through the throwaway squid. Returns the HTTP status and the body (without the status line).</summary>
    public async Task<(string Code, string Body)> RuleProbeAsync(string method, string url)
    {
        var (_, o, _) = await Docker("run", "--rm", "--network", _ruleNet, "--entrypoint", "curl", ClaudeImage,
            "-sS", "-m", "10", "--path-as-is", "-X", method, "--proxy", $"http://{_ruleSquid}:3128", "-w", "\n%{http_code}", url);
        var text = o.TrimEnd();
        var nl = text.LastIndexOf('\n');
        return nl < 0 ? (text, "") : (text[(nl + 1)..].Trim(), text[..nl].TrimEnd('\r'));
    }

    /// <summary>
    /// The profile bypasses the proxy for <c>model-gw</c>; the test gateway has another name, so both spellings of the
    /// variable are overridden (the CLI reads the lower-case one first).
    /// </summary>
    private string[] TestNoProxy()
    {
        var list = $"localhost,127.0.0.1,{AgentRunProfile.ModelGatewayHost},{_gwName}";
        return ["-e", $"NO_PROXY={list}", "-e", $"no_proxy={list}"];
    }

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
        if (Available)
        {
            try { RuleProxyAvailable = (await StartRuleProxyAsync()).Length == 0; }
            catch (Exception) { RuleProxyAvailable = false; }
            if (!RuleProxyAvailable && Required)
                throw new InvalidOperationException("AIBOARD_TEST_REQUIRE_DOCKER=1 but the throwaway squid for the local-model rule could not start.");
            try { GatewayWhy = await StartGatewayAsync(); }
            catch (Exception e) { GatewayWhy = "Starting the test gateway failed: " + e.Message; }
            GatewayAvailable = GatewayWhy.Length == 0;
            if (!GatewayAvailable && Required)
                throw new InvalidOperationException("AIBOARD_TEST_REQUIRE_DOCKER=1 but the model gateway test setup is not usable: " + GatewayWhy);
        }
    }

    public async Task DisposeAsync()
    {
        foreach (var name in new[] { _gwName, _fakeName, _ruleSquid, _ruleHost })
            if (name.Length > 0) await Docker("rm", "-f", name);
        foreach (var net in new[] { _gwEgressNet, _ruleNet })
            if (net.Length > 0) await Docker("network", "rm", net);
        try { if (_root.Length > 0 && Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }

    /// <summary>A run token the test gateway accepts (or, with the options, one it must refuse).</summary>
    public string GatewayToken(string aud = RunClaims.ModelAudience, int seconds = 1800, string provider = "claude", byte[]? key = null) =>
        RunToken.Issue(key ?? _gwKey,
            new RunClaims(aud, "aiboard-run-isolation-1-test", 1, "isolation", provider, DateTimeOffset.UtcNow.AddSeconds(seconds)));

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "task-board.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root (task-board.sln) not found.");
    }

    /// <summary>The fake upstream's record of what reached it (header names, body keys, tool names; never bodies).</summary>
    public async Task<JsonElement> FakeSeenAsync()
    {
        var (_, o, e) = await Docker("exec", _fakeName, "curl", "-s", "http://localhost:8080/__seen");
        using var doc = JsonDocument.Parse(o);
        return doc.RootElement.Clone();
    }

    private async Task<string> StartGatewayAsync()
    {
        var (img, _, _) = await Docker("image", "inspect", GatewayImage);
        if (img != 0) return $"image {GatewayImage} is missing (pwsh scripts/egress-proxy.ps1 up builds aiboard-model-gw:local; AIBOARD_TEST_GW_IMAGE names another).";

        var id = Guid.NewGuid().ToString("N")[..8];
        _gwName = "aiboard-test-gw-" + id;
        _fakeName = "aiboard-test-fake-" + id;
        _gwEgressNet = "aiboard-test-eg-" + id;

        var dir = Path.Combine(_root, "gw");
        Directory.CreateDirectory(dir);
        _gwKey = RunTokenKeyFile.Read(WriteGatewayFile(dir, "model-gw.key", RunTokenKeyFile.Generate()));
        WriteGatewayFile(dir, "claude.env", $"CLAUDE_CODE_OAUTH_TOKEN={DummyClaudeToken}\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

        var (net, _, netErr) = await Docker("network", "create", _gwEgressNet);
        if (net != 0) return "network create failed: " + netErr;

        var fakeDir = DockerMountBuilderBase.NormalizeHostPath(Path.Combine(RepoRoot(), "lambda", "tests", "fixtures", "fake-anthropic"));
        var (fake, _, fakeErr) = await Docker("run", "-d", "--name", _fakeName, "--network", _gwEgressNet, "--network-alias", "fake-anthropic",
            "-v", $"{fakeDir}:/f:ro", "--entrypoint", "node", ClaudeImage, "/f/server.js");
        if (fake != 0) return "fake upstream did not start: " + fakeErr;

        var (gw, _, gwErr) = await Docker("run", "-d", "--name", _gwName, "--network", _gwEgressNet,
            "--read-only", "--tmpfs", "/tmp", "--cap-drop", "ALL", "--security-opt", "no-new-privileges", "--pids-limit", "256", "--memory", "512m",
            "-e", "ASPNETCORE_ENVIRONMENT=Development", "-e", "ModelGateway__AnthropicUpstream=http://fake-anthropic:8080",
            "-v", $"{DockerMountBuilderBase.NormalizeHostPath(Path.Combine(dir, "claude.env"))}:/run/secrets/claude_token:ro",
            "-v", $"{DockerMountBuilderBase.NormalizeHostPath(Path.Combine(dir, "model-gw.key"))}:/run/secrets/model_gw_key:ro",
            GatewayImage);
        if (gw != 0) return "test gateway did not start: " + gwErr;
        var (join, _, joinErr) = await Docker("network", "connect", AgentRunProfile.AgentsNetwork, _gwName);
        if (join != 0) return "test gateway could not join the agents network: " + joinErr;

        for (var i = 0; i < 60; i++)
        {
            var (_, health, _) = await Docker("inspect", _gwName, "--format", "{{.State.Health.Status}}");
            if (health.Trim() == "healthy") return "";
            await Task.Delay(1000);
        }
        return "test gateway did not become healthy.";
    }

    private static string WriteGatewayFile(string dir, string name, string content)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        return path;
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
        // The pre-P3-6 rows run on the owner's shared network on purpose (their proxy and gateways live there); the slot rows pass a slot.
        var (args, image, ctx, extra) = await BuildRunAsync(kind, AgentRunProfile.AgentsNetwork);
        extraDockerFlags = [.. extraDockerFlags, .. extra];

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

    /// <summary>
    /// P3-6: starts a detached container from the executor's real argument list for <paramref name="kind"/> on
    /// <paramref name="network"/> (a test slot), its command swapped for <c>sleep</c>. Returns its name; the caller removes it.
    /// </summary>
    public async Task<(string Name, DockerMountContext Context)> StartAgentAsync(AgentKind kind, string network, int seconds = 180)
    {
        var (args, image, ctx, extra) = await BuildRunAsync(kind, network);
        var cut = Array.LastIndexOf(args, image);
        Assert.True(cut > 0, "image not found in the argument list");
        var name = args[Array.IndexOf(args, "--name") + 1];
        // "run" first, then -d; the executor's own flags (including --rm and -i) stay.
        var run = new[] { args[0], "-d" }.Concat(args[1..cut]).Concat(extra).Append(image).Concat(["sleep", seconds.ToString()]).ToArray();
        var (exit, _, err) = await ProcessRunner.RunProcessAsync("docker", run, _worktree, 120, CancellationToken.None, agentName: "isolation slot agent");
        if (exit != 0)
        {
            await ctx.DisposeAsync();
            throw new InvalidOperationException("could not start the agent container: " + err);
        }
        return (name, ctx);
    }

    /// <summary>The executor's real argument list for <paramref name="kind"/> (on <paramref name="network"/> when given), its mounts, and any extra flags the kind needs.</summary>
    private async Task<(string[] Args, string Image, DockerMountContext Context, string[] ExtraFlags)> BuildRunAsync(AgentKind kind, string? network)
    {
        var ct = CancellationToken.None;
        string[] args;
        string image;
        DockerMountContext ctx;
        string[] extraDockerFlags = [];
        switch (kind)
        {
            case AgentKind.Claude:
            {
                // Token mode is the only mode (P3-b): a run token for the TEST gateway when there is one, else a dummy value.
                var o = new DockerClaudeAgentOptions { RunSecretsRoot = Path.Combine(_root, "secrets") };
                image = o.ImageName;
                var run = new RunCredential(GatewayAvailable ? GatewayToken() : "aiboard1.dummy.dummy", GatewayAvailable ? GatewayUrl : ModelGatewayOptions.DefaultUrl);
                ctx = await new DockerClaudeMountBuilder(NullLogger<DockerClaudeMountBuilder>.Instance)
                    .BuildAsync(_worktree, o, ct, run);
                var ex = new DockerClaudeAgentExecutor(Options.Create(o), TestProject.Key, NullLogger<DockerClaudeAgentExecutor>.Instance);
                args = ex.BuildDockerArgumentList(ex.BuildContainerName("1"), _prompts, ["--print"], ctx, network: network);
                if (GatewayAvailable) extraDockerFlags = [.. extraDockerFlags, .. TestNoProxy()];
                break;
            }
            case AgentKind.ClaudeQwen:
            {
                var o = new DockerClaudeQwenAgentOptions();
                image = o.ImageName;
                ctx = await new DockerClaudeQwenMountBuilder(NullLogger<DockerClaudeQwenMountBuilder>.Instance)
                    .BuildAsync(_worktree, o, null, ct);
                var ex = new DockerClaudeQwenAgentExecutor(Options.Create(o), TestProject.Key, NullLogger<DockerClaudeQwenAgentExecutor>.Instance);
                args = ex.BuildDockerArgumentList(ex.BuildContainerName("1"), _prompts, ["--print"], ctx, network: network);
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
                args = ex.BuildDockerArgumentList(ex.BuildContainerName("1"), _schema, "/tmp/codex-schema.json", ["exec"], ctx, network);
                break;
            }
        }

        return (args, image, ctx, extraDockerFlags);
    }

    public Task<(int Exit, string Out)> ProbeAsync(AgentKind kind, string script) => ProbeAsync(kind, script, []);

    /// <summary>
    /// A6 positive path: the REAL Claude CLI in the executor's real container profile and argument list, its model calls going
    /// to the test gateway (run token, <c>ANTHROPIC_BASE_URL</c> from the executor's mount builder) and on to the fake upstream.
    /// </summary>
    public async Task<(int Exit, string Out, string Err)> RunClaudeCliAsync()
    {
        var o = new DockerClaudeAgentOptions { RunSecretsRoot = Path.Combine(_root, "secrets"), TimeoutSeconds = 120 };
        var ex = new DockerClaudeAgentExecutor(Options.Create(o), TestProject.Key, NullLogger<DockerClaudeAgentExecutor>.Instance);
        var context = new AgentExecutionContext("1", "t", _worktree, "Reply with the structured outcome.", Path.Combine(_prompts, "system.md"),
            "claude-haiku-4-5-20251001", BuiltInTools: ["Read"]);
        var cli = ex.BuildClaudeArgumentList(context, $"{o.PromptMountPoint}/system.md");
        await using var ctx = await new DockerClaudeMountBuilder(NullLogger<DockerClaudeMountBuilder>.Instance)
            .BuildAsync(_worktree, o, CancellationToken.None, new RunCredential(GatewayToken(), GatewayUrl));
        var args = ex.BuildDockerArgumentList(ex.BuildContainerName("1"), _prompts, cli, ctx, network: AgentRunProfile.AgentsNetwork);
        // Same list the executor runs; only the proxy bypass for the test gateway's name is added (compose names it model-gw).
        var cut = Array.LastIndexOf(args, o.ImageName);
        var run = args[..cut].Concat(TestNoProxy()).Concat(args[cut..]).ToArray();
        return await ProcessRunner.RunProcessAsync("docker", run, _worktree, 150, CancellationToken.None,
            stdinData: "Reply with the structured outcome.", agentName: "claude cli through the gateway");
    }

    /// <summary>
    /// P3-2 effective-tools proof. Runs the real image with the real builder's CLI flags (<c>--tools</c>, <c>--disallowedTools</c>,
    /// <c>--strict-mcp-config</c>) on <c>--network none</c>, with no credential, no env file and no mount, and returns the first
    /// <c>system/init</c> line the CLI prints. The CLI prints it before it needs a login, so no model call happens.
    /// </summary>
    /// <param name="workspace">Host folder mounted read-only at <c>/workspace</c> (the working directory), or none.</param>
    public async Task<JsonElement> InitLineAsync(AgentKind kind, IReadOnlyList<string>? tools, string? workspace = null)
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
            "--cap-drop", "ALL",
        };
        if (workspace is not null)
            run.AddRange(["-v", Path.GetFullPath(workspace).Replace('\\', '/') + ":/workspace:ro", "-w", "/workspace"]);
        run.AddRange([ClaudeImage, "claude"]);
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

    [Theory]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.ClaudeQwen)]
    public async Task ToolsProof_DefaultToolsLoadTheRepoSkills_StillNoMcp(AgentKind kind)
    {
        if (!fx.Available) return;
        var ws = Directory.CreateTempSubdirectory("aiboard-skill-probe-");
        try
        {
            var dir = Directory.CreateDirectory(Path.Combine(ws.FullName, ".claude", "skills", "repo-probe-skill"));
            await File.WriteAllTextAsync(Path.Combine(dir.FullName, "SKILL.md"),
                "---\nname: repo-probe-skill\ndescription: Probe skill for the sandbox test.\n---\nSay hello.\n");
            if (!OperatingSystem.IsWindows())
            {
                // CreateTempSubdirectory is 0700; the container's agent user (uid 1000) must be able to read it.
                const UnixFileMode ReadDir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
                foreach (var d in Directory.GetDirectories(ws.FullName, "*", SearchOption.AllDirectories).Append(ws.FullName))
                    File.SetUnixFileMode(d, ReadDir);
            }

            var init = await fx.InitLineAsync(kind, null, ws.FullName);

            Assert.Contains("Skill", init.GetProperty("tools").EnumerateArray().Select(t => t.GetString()));
            Assert.Contains("repo-probe-skill", init.GetProperty("skills").EnumerateArray().Select(t => t.GetString()));
            Assert.Equal(0, init.GetProperty("mcp_servers").GetArrayLength());
        }
        finally
        {
            ws.Delete(recursive: true);
        }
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
    public async Task Row4_TheOpenAiProviderAndTheRegistriesAreReached_AnthropicIsNot(AgentKind kind)
    {
        if (!fx.Available) return;
        // Anthropic is not on the list any more: Claude goes through the model gateway (P3-b, D24). Still open, on purpose
        // and documented: .openai.com/.chatgpt.com and the registries, for every agent (no Codex gateway yet).
        var urls = new[] { "https://chatgpt.com", "https://registry.npmjs.org" };
        // One retry: these are live endpoints. Any HTTP status counts as reached.
        var script = string.Join("; ", urls.Select(u =>
            $"for i in 1 2; do c=$(curl -sS -m 15 -o /dev/null -w '%{{http_code}}' --proxy {P} '{u}' 2>&1); case $c in [1-5][0-9][0-9]) break;; esac; done; echo \"{u} => $c\""));
        var (_, o) = await fx.ProbeAsync(kind, script);
        foreach (var u in urls)
            Assert.Matches(@"=> [1-5]\d\d\s*$", Line(o, u + " =>"));
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Row4b_AnthropicThroughTheProxyIsRefused_ForEveryKind(AgentKind kind)
    {
        if (!fx.Available) return;
        // The Phase 3 exit row (A10): the CONNECT to Anthropic is a squid 403. Every Anthropic domain the old list held.
        var urls = new[] { "https://api.anthropic.com", "https://statsig.anthropic.com", "https://claude.ai", "https://console.claude.com" };
        var (_, o) = await fx.ProbeAsync(kind, string.Join("; ", urls.Select(u => Code(u))));
        foreach (var u in urls)
        {
            var line = Line(o, u + " =>");
            Assert.False(line == "", $"no result for {u}:\n{o}");
            Assert.Contains("403", line);
        }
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
        // The proxy also joins every slot network (P3-6); before the owner reruns `up` it has none of them.
        var allowed = new HashSet<string>(NetworkSlots.DefaultSlotNames()) { "aiboard-agents", "aiboard-egress", "llm-net" };
        Assert.Subset(allowed, names);
    }

    // ── row 11 ──────────────────────────────────────────────────────────────

    [Theory, MemberData(nameof(Kinds))]
    public async Task Row11_WithoutAReachableProxyTheAllowedHostsFail_FailClosed(AgentKind kind)
    {
        if (!fx.Available) return;
        // The proxy name resolves to nothing: the same failure the agent sees when the proxy is down.
        var down = "http://egress-proxy-down:3128";
        var urls = new[] { "https://chatgpt.com", "https://registry.npmjs.org" };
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
                $"c=$(curl -sS -m 8 -o /dev/null -w '%{{http_code}}' --proxy {P} https://chatgpt.com 2>&1); echo \"r => $c\"");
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

    // ── rows 16 to 22: the model gateway (P3-b). A gateway the TEST started, fake upstream, nothing spends a subscription ──

    private bool GatewayRows => fx.Available && fx.GatewayAvailable;

    /// <summary>curl through no proxy to the test gateway: prints "label => status".</summary>
    private string Gw(string label, string path, string? token, string body = "{}", string method = "POST", string extraHeaders = "", string extraCurl = "")
    {
        var auth = token is null ? "" : $"-H 'Authorization: Bearer {token}'";
        return $"c=$(curl -sS -m 10 --noproxy '*' --path-as-is -X {method} -o /dev/null -w '%{{http_code}}' {auth} {extraHeaders} {extraCurl} " +
               $"-H 'content-type: application/json' -d '{body}' '{fx.GatewayUrl}{path}' 2>&1); echo \"{label} => $c\"";
    }

    private const string GoodBody = "{\"model\":\"claude-haiku-4-5-20251001\",\"max_tokens\":8,\"messages\":[{\"role\":\"user\",\"content\":\"hi\"}]}";

    [Fact]
    public async Task Row22_ClaudeConfigIsAnAgentOwnedTmpfs_SoTheBashToolCanCreateSessionEnv_OnAnyHost()
    {
        if (!fx.Available) return;
        // A host folder bind-mounted at ~/.claude belongs to the worker's uid; on a Linux host the agent (uid 1000) can't create
        // session-env in it (EACCES, P3-4 CI). A tmpfs owned by the agent can, whatever the host's ownership rules are.
        var script =
            "mkdir -p \"$HOME/.claude/session-env\" && echo made=1; echo owner=$(stat -c %u \"$HOME/.claude\"); " +
            "grep ' /home/agent/.claude ' /proc/mounts | cut -d' ' -f1,3; " +
            "grep ' /home/agent/.claude ' /proc/mounts | grep -c nosuid";
        var (_, o) = await fx.ProbeAsync(AgentKind.Claude, script);
        Assert.Contains("made=1", o);
        Assert.Contains("owner=1000", o);
        Assert.Contains("tmpfs tmpfs", o);
        var (_, q) = await fx.ProbeAsync(AgentKind.ClaudeQwen, script);
        Assert.Contains("made=1", q);
        Assert.Contains("owner=1000", q);
    }

    [Fact]
    public async Task Row16_TheClaudeContainerHoldsNoLogin_OnlyTheRunToken()
    {
        if (!GatewayRows) return;
        var script =
            "test ! -e \"$HOME/.claude.json\"; echo nojson=$?; test ! -e \"$HOME/.claude/.credentials.json\"; echo nocreds=$?; " +
            "test ! -e \"$HOME/.claude/credentials.json\"; echo nocreds2=$?; " +
            "env | grep -c '^CLAUDE_CODE_OAUTH_TOKEN='; env | grep '^CLAUDE_CODE_OAUTH_TOKEN=' | cut -c1-33; " +
            "env | grep '^ANTHROPIC_BASE_URL='; env | grep -c 'ANTHROPIC_API_KEY'; " +
            $"env | grep -c '{AgentIsolationFixture.DummyClaudeToken}'";
        var (_, o) = await fx.ProbeAsync(AgentKind.Claude, script);
        Assert.Contains("nojson=0", o);
        Assert.Contains("nocreds=0", o);
        Assert.Contains("nocreds2=0", o);
        Assert.Contains("CLAUDE_CODE_OAUTH_TOKEN=aiboard1.", o);
        Assert.Contains($"ANTHROPIC_BASE_URL={fx.GatewayUrl}", o);
        // The real token is not in the container's environment (the last count is 0, the API key count is 0).
        var counts = o.Split('\n').Select(l => l.Trim()).Where(l => l is "0" or "1").ToArray();
        Assert.Equal(["1", "0", "0"], counts); // one token variable, no ANTHROPIC_API_KEY, no real token
        Assert.DoesNotContain(AgentIsolationFixture.DummyClaudeToken, o);
    }

    [Theory]
    [InlineData("POST", "//v1/messages")]
    [InlineData("POST", "/v1/messages/batches")]
    [InlineData("POST", "/v1/messages/count_tokens")]
    [InlineData("POST", "/v1/messages/../models")]
    [InlineData("GET", "/v1/messages")]
    [InlineData("POST", "/v1/models")]
    public async Task Row17_GatewayRoutes_OnlyPostV1Messages_AllElseIs404(string method, string path)
    {
        if (!GatewayRows) return;
        var (_, o) = await fx.ProbeAsync(AgentKind.Claude, Gw("r", path, fx.GatewayToken(), GoodBody, method));
        Assert.Matches(@"r => 404\s*$", o);
    }

    [Theory]
    [InlineData("x-api-key")]
    [InlineData("no token")]
    [InlineData("expired")]
    [InlineData("other key")]
    [InlineData("tools audience")]
    public async Task Row18_GatewayRefusesBadTokens_401(string kind)
    {
        if (!GatewayRows) return;
        var token = kind switch
        {
            "no token" => null,
            "expired" => fx.GatewayToken(seconds: -5),
            "other key" => fx.GatewayToken(key: new byte[32]),
            "tools audience" => fx.GatewayToken(aud: RunClaims.ToolsAudience),
            _ => fx.GatewayToken(),
        };
        var extra = kind == "x-api-key" ? "-H 'x-api-key: sk-ant-anything'" : "";
        var (_, o) = await fx.ProbeAsync(AgentKind.Claude, Gw("r", "/v1/messages", token, GoodBody, extraHeaders: extra));
        Assert.Matches(@"r => 401\s*$", o);
    }

    [Theory]
    [InlineData("image url source")]
    [InlineData("server tool")]
    [InlineData("mcp_servers")]
    [InlineData("duplicate tools key")]
    [InlineData("unknown beta")]
    [InlineData("extra top-level key")]
    public async Task Row19_GatewayRefusesWhatTheCliNeverSends_403(string kind)
    {
        if (!GatewayRows) return;
        var body = kind switch
        {
            "image url source" => "{\"model\":\"m\",\"max_tokens\":8,\"messages\":[{\"role\":\"user\",\"content\":[{\"type\":\"image\",\"source\":{\"type\":\"url\",\"url\":\"https://example.com/i.png\"}}]}]}",
            "server tool" => "{\"model\":\"m\",\"max_tokens\":8,\"messages\":[],\"tools\":[{\"type\":\"web_search_20250305\",\"name\":\"web_search\"}]}",
            "mcp_servers" => "{\"model\":\"m\",\"max_tokens\":8,\"messages\":[],\"mcp_servers\":[{\"type\":\"url\",\"url\":\"https://example.com\",\"name\":\"x\"}]}",
            "duplicate tools key" => "{\"model\":\"m\",\"max_tokens\":8,\"messages\":[],\"tools\":[],\"tools\":[]}",
            "extra top-level key" => "{\"model\":\"m\",\"max_tokens\":8,\"messages\":[],\"container\":\"c\"}",
            _ => GoodBody,
        };
        var beta = kind == "unknown beta" ? "-H 'anthropic-beta: oauth-2025-04-20,mcp-client-2025-04-04'" : "";
        var (_, o) = await fx.ProbeAsync(AgentKind.Claude, Gw("r", "/v1/messages", fx.GatewayToken(), body, extraHeaders: beta));
        Assert.Matches(@"r => 403\s*$", o);
    }

    [Fact]
    public async Task Row20_TheGatewayIsOnlyReachedDirectly_NotThroughTheProxy()
    {
        if (!GatewayRows) return;
        // The proxy has no rule for the gateway: an agent that sends its calls through it gets a 403 (NO_PROXY exists for the CLI).
        // env -u: this probe's NO_PROXY (set for the test gateway's name, see TestNoProxy) must not hide the proxy's answer.
        var script = $"c=$(env -u NO_PROXY -u no_proxy curl -sS -m 10 -o /dev/null -w '%{{http_code}}' --proxy {P} '{fx.GatewayUrl}/healthz' 2>&1); echo \"{fx.GatewayUrl}/healthz => $c\"; " +
                     $"c=$(curl -sS -m 10 --noproxy '*' -o /dev/null -w '%{{http_code}}' {fx.GatewayUrl}/healthz 2>&1); echo \"direct => $c\"";
        var (_, o) = await fx.ProbeAsync(AgentKind.Claude, script);
        Assert.Contains("403", Line(o, "/healthz =>"));
        Assert.Matches(@"direct => 200\s*$", o);
    }

    [Fact]
    public async Task Row21_TheRealCliAnswersThroughTheGateway_AndTheUpstreamSeesOnlyAllowlistedThings()
    {
        if (!GatewayRows) return;
        var (exit, o, err) = await fx.RunClaudeCliAsync();
        Assert.True(exit == 0, $"claude exited {exit}\nstdout (tail): {o[Math.Max(0, o.Length - 1500)..]}\nstderr: {err[..Math.Min(1500, err.Length)]}");
        Assert.Contains("\"structured_output\":{\"outcome\":\"COMPLETE\"", o);

        var seen = await fx.FakeSeenAsync();
        Assert.True(seen.GetArrayLength() >= 1);
        var allowedKeys = RequestPolicyKeys();
        foreach (var request in seen.EnumerateArray())
        {
            Assert.Equal("/v1/messages", request.GetProperty("path").GetString());
            Assert.False(request.TryGetProperty("unexpected", out _));
            Assert.All(request.GetProperty("keys").EnumerateArray().Select(k => k.GetString()!), k => Assert.Contains(k, allowedKeys));
            // The upstream got the gateway's token, never the run token.
            Assert.Equal("Bearer " + AgentIsolationFixture.DummyClaudeToken, request.GetProperty("authorization").GetString());
            var names = request.GetProperty("headerNames").EnumerateArray().Select(h => h.GetString()!).ToArray();
            Assert.All(names, h => Assert.True(
                h is "accept" or "anthropic-beta" or "anthropic-version" or "authorization" or "content-length" or "content-type" or "host"
                    or "user-agent" or "x-app" or "x-claude-code-session-id" || h.StartsWith("x-stainless-", StringComparison.Ordinal),
                $"unexpected header reached the upstream: {h}"));
            Assert.All(request.GetProperty("tools").EnumerateArray().Select(t => t.GetString()!),
                t => Assert.Contains(t, new[] { "Read", "StructuredOutput" }));
        }
    }

    // The gateway's own allowlist, not a copy of it.
    private static IReadOnlySet<string> RequestPolicyKeys() => TaskBoard.ModelGateway.RequestPolicy.TopLevelKeys;

    // ── row 13: the local-model rule of the SHIPPED squid.conf (A8) ──
    // Tested on a throwaway squid with the repo's real config and a fake model host (aliases llama-server and llm-proxy) on a
    // private network. Never against the owner's llm-proxy: it serves GPU claim/release (they stop and start containers).

    [Theory]
    [InlineData("llama-server", "/v1/messages")]
    [InlineData("llama-server", "/v1/messages?beta=true")]
    [InlineData("llm-proxy", "/v1/messages")]
    public async Task Row13_LocalModelHost_OnlyPostV1MessagesIsReached(string host, string path)
    {
        if (!fx.Available || !fx.RuleProxyAvailable) return;
        var (code, body) = await fx.RuleProbeAsync("POST", $"http://{host}:8080{path}");
        Assert.Equal("200", code);
        Assert.Equal("hit POST " + path, body);
    }

    [Theory]
    [InlineData("GET", "llama-server", "/v1/gpu/claim")]
    [InlineData("POST", "llama-server", "/v1/gpu/claim")]
    [InlineData("POST", "llama-server", "/v1/gpu/release")]
    [InlineData("GET", "llm-proxy", "/internal/logs")]
    [InlineData("POST", "llm-proxy", "/api/prompt")]
    [InlineData("GET", "llm-proxy", "/v1/messages")]
    [InlineData("POST", "llm-proxy", "/v1/messages/x")]
    [InlineData("POST", "llm-proxy", "/v1/messagesX")]
    [InlineData("POST", "llm-proxy", "/v1/messages/../gpu/claim")]
    [InlineData("GET", "llama-server", "/health")]
    [InlineData("POST", "llama-server:9000", "/v1/messages")]
    [InlineData("POST", "comfyui", "/v1/messages")]
    public async Task Row13b_LocalModelHost_GpuControlLogsAndEveryOtherRequestAreDenied(string method, string host, string path)
    {
        if (!fx.Available || !fx.RuleProxyAvailable) return;
        var hostPort = host.Contains(':') ? host : host + ":8080";
        var (code, _) = await fx.RuleProbeAsync(method, $"http://{hostPort}{path}");
        Assert.Equal("403", code);
    }

    // ── row 14: local Qwen, live (needs the owner's llm-net; not in CI). Only requests squid denies, none reaches the host. ──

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
        var profile = AgentRunProfile.Build(new DockerClaudeAgentOptions(), AgentKind.Claude, AgentRunProfile.AgentsNetwork).ToArray();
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

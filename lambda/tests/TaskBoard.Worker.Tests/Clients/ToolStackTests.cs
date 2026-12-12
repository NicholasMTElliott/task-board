using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskBoard.RunTokens;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>
/// P3-3 integration (B10): the real sandbox CLI, the executor's real arguments and env file, the real tool gateway and web reader
/// images, a fake model upstream scripted to call the web tools, and a fixture origin on a throwaway network. No credentials, no
/// internet, nothing of the owner's stack: every container and network here is named aiboard-test-tool-*. Without Docker or the
/// images the tests return early; AIBOARD_TEST_REQUIRE_DOCKER=1 (CI) makes that a failure instead.
/// </summary>
public class ToolStackFixture : IAsyncLifetime
{
    public static bool Required => Environment.GetEnvironmentVariable("AIBOARD_TEST_REQUIRE_DOCKER") == "1";

    public string ClaudeImage { get; } = Environment.GetEnvironmentVariable("AIBOARD_TEST_CLAUDE_IMAGE") ?? "aiboard-agent-sandbox:latest";
    private string ModelGwImage { get; } = Environment.GetEnvironmentVariable("AIBOARD_TEST_GW_IMAGE") ?? "aiboard-model-gw:local";
    private string ToolGwImage { get; } = Environment.GetEnvironmentVariable("AIBOARD_TEST_TOOL_GW_IMAGE") ?? "aiboard-tool-gw:local";
    private string ReaderImage { get; } = Environment.GetEnvironmentVariable("AIBOARD_TEST_READER_IMAGE") ?? "aiboard-web-reader:local";

    public bool Available { get; private set; }
    public string Why { get; private set; } = "";

    private readonly string _id = Guid.NewGuid().ToString("N")[..8];
    protected string N(string what) => $"aiboard-test-tool-{what}-{_id}";
    public string Root { get; private set; } = "";
    public string ToolGatewayName => N("gw");
    public string OriginName => N("origin");
    public string ProxyName => N("proxy");
    public string FakeName => N("fake");
    protected readonly List<string> _containers = [];
    protected readonly List<string> _networks = [];
    public string ReaderKeyFile { get; private set; } = "";
    public string ModelKeyFile { get; private set; } = "";
    public string ToolsKeyFile { get; private set; } = "";
    public string AgentsNetwork => N("agents");

    /// <summary>
    /// Two throwaway slot networks (P3-6). The executor leases one per run, as in production; the proxy and both gateways are on
    /// both under their service names. Test-only names and 10.214.x.x subnets: never the owner's slots.
    /// </summary>
    public IReadOnlyList<string> SlotNames => [N("slot1"), N("slot2")];

    public static async Task<(int Exit, string Out, string Err)> Docker(params string[] args) =>
        await ProcessRunner.RunProcessAsync("docker", args, Directory.GetCurrentDirectory(), 120, CancellationToken.None, agentName: "tool stack test");

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "task-board.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repo root (task-board.sln) not found.");
    }

    public async Task InitializeAsync()
    {
        try { Why = await StartAsync(); }
        catch (Exception e) { Why = "Starting the tool stack failed: " + e.Message; }
        Available = Why.Length == 0;
        if (!Available && Required)
            throw new InvalidOperationException("AIBOARD_TEST_REQUIRE_DOCKER=1 but the tool stack test setup is not usable: " + Why);
    }

    public virtual async Task DisposeAsync()
    {
        foreach (var c in _containers) await Docker("rm", "-f", "-v", c);
        foreach (var n in _networks) await Docker("network", "rm", n);
        try { if (Root.Length > 0 && Directory.Exists(Root)) Directory.Delete(Root, recursive: true); } catch { }
    }

    protected static string Host(string path) => DockerMountBuilderBase.NormalizeHostPath(path);

    /// <summary>The egress proxy of this stack. The default only records and refuses (P3-3); the red-team stack runs the shipped squid.</summary>
    protected virtual async Task<string> StartProxyAsync(string fixtures) =>
        await StartContainer(ProxyName, ["--network", N("agents"), "--network-alias", "egress-proxy", "-v", $"{Host(Path.Combine(fixtures, "recording-proxy"))}:/f:ro", "--entrypoint", "node"], ClaudeImage, "/f/server.js");

    /// <summary>Called once the stack is healthy; a non-empty result is a setup failure.</summary>
    protected virtual Task<string> StartExtrasAsync() => Task.FromResult("");

    protected async Task<string> Run(string what, params string[] args)
    {
        var (code, _, err) = await Docker(args);
        return code == 0 ? "" : $"{what} failed: {err.Trim()}";
    }

    private async Task<string> StartAsync()
    {
        var (info, _, _) = await Docker("info", "--format", "{{.ServerVersion}}");
        if (info != 0) return "Docker is not running.";
        foreach (var image in new[] { ClaudeImage, ModelGwImage, ToolGwImage, ReaderImage })
        {
            var (code, _, _) = await Docker("image", "inspect", image);
            if (code != 0) return $"image {image} is missing (pwsh scripts/build-sandbox.ps1; pwsh scripts/egress-proxy.ps1 up builds the gateway images; AIBOARD_TEST_*_IMAGE name others).";
        }

        Root = Path.Combine(Path.GetTempPath(), "aiboard-toolstack-" + _id);
        Directory.CreateDirectory(Root);
        var keys = Path.Combine(Root, "keys");
        Directory.CreateDirectory(keys);
        ModelKeyFile = WriteFile(keys, "model-gw.key", RunTokenKeyFile.Generate());
        ToolsKeyFile = WriteFile(keys, "tools.key", RunTokenKeyFile.Generate());
        var readerKey = ReaderKeyFile = WriteFile(keys, "web-reader.key", RunTokenKeyFile.Generate());
        var claudeEnv = WriteFile(keys, "claude.env", "CLAUDE_CODE_OAUTH_TOKEN=tool-stack-dummy-real-token-0123456789\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(keys, (UnixFileMode)0b111_101_101);

        // networks: agents (agent + gateways + recording proxy), tools (tool-gw <-> reader), origin (reader <-> fixture origin),
        // fake (model gateway <-> fake upstream). All internal: nothing here has a route out.
        foreach (var n in new[] { N("agents"), N("tools"), N("origin"), N("fakeup") })
        {
            if (await Run("network create", "network", "create", "--internal", n) is { Length: > 0 } e) return e;
            _networks.Add(n);
        }
        foreach (var n in SlotNames)
        {
            if (await TestSlotNetworks.CreateAsync(n) is { Length: > 0 } slotFailure) return slotFailure;
            _networks.Add(n);
        }

        var fixtures = Path.Combine(RepoRoot(), "lambda", "tests", "fixtures");
        string Fx(string dir) => Host(Path.Combine(fixtures, dir));

        if (await StartContainer(FakeName, ["--network", N("fakeup"), "--network-alias", "fake-anthropic", "-v", $"{Fx("fake-anthropic")}:/f:ro", "--entrypoint", "node"], ClaudeImage, "/f/server.js") is { Length: > 0 } f) return f;
        if (await StartContainer(ModelGwName, ["--network", N("fakeup"), "--read-only", "--tmpfs", "/tmp", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
                "-e", "ASPNETCORE_ENVIRONMENT=Development", "-e", "ModelGateway__AnthropicUpstream=http://fake-anthropic:8080",
                "-v", $"{Host(claudeEnv)}:/run/secrets/claude_token:ro", "-v", $"{Host(ModelKeyFile)}:/run/secrets/model_gw_key:ro"], ModelGwImage) is { Length: > 0 } m) return m;
        if (await Run("model gateway network", "network", "connect", "--alias", AgentRunProfile.ModelGatewayHost, N("agents"), ModelGwName) is { Length: > 0 } mc) return mc;

        if (await StartProxyAsync(fixtures) is { Length: > 0 } p) return p;

        if (await StartContainer(OriginName, ["--user", "0", "--network", N("origin"), "--network-alias", "origin.example.test", "-v", $"{Fx("fake-origin")}:/f:ro", "--entrypoint", "node"], ClaudeImage, "/f/server.js") is { Length: > 0 } o) return o;
        // P3-4 (A6): only the fixture origin's own address is allowed, not its network: the network's gateway stays blocked, as in production.
        var (sc, ip, se) = await Docker("inspect", OriginName, "--format", "{{(index .NetworkSettings.Networks \"" + N("origin") + "\").IPAddress}}");
        var originCidr = ip.Trim().Length > 0 && !ip.Contains(':') ? ip.Trim() + "/32" : null;
        if (sc != 0 || originCidr is null) return "could not read the origin address: " + se;

        if (await StartContainer(ReaderName, ["--network", N("origin"), "--read-only", "--tmpfs", "/tmp", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
                "-e", "ASPNETCORE_ENVIRONMENT=Development", "-e", $"WebReader__TestAllowCidrs__0={originCidr}", "-e", $"WebReader__SearxngUrl=http://{OriginName}:8080",
                "-v", $"{Host(readerKey)}:/run/secrets/web_reader_key:ro"], ReaderImage) is { Length: > 0 } r) return r;
        if (await Run("reader network", "network", "connect", N("tools"), ReaderName) is { Length: > 0 } rc) return rc;

        if (await StartContainer(ToolGatewayName, ["--network", N("tools"), "--read-only", "--tmpfs", "/tmp", "--cap-drop", "ALL", "--security-opt", "no-new-privileges",
                "-e", $"ToolGateway__ReaderUrl=http://{ReaderName}:8080", "-v", "/var/log/aiboard-tools",
                "-v", $"{Host(ToolsKeyFile)}:/run/secrets/tools_key:ro", "-v", $"{Host(readerKey)}:/run/secrets/web_reader_key:ro"], ToolGwImage) is { Length: > 0 } t) return t;
        if (await Run("tool gateway network", "network", "connect", "--alias", AgentRunProfile.ToolGatewayHost, N("agents"), ToolGatewayName) is { Length: > 0 } tc) return tc;
        // As compose attaches the three services to every slot, under their service names.
        foreach (var slot in SlotNames)
        {
            if (await Run("proxy slot", "network", "connect", "--alias", "egress-proxy", slot, ProxyName) is { Length: > 0 } a) return a;
            if (await Run("model gateway slot", "network", "connect", "--alias", AgentRunProfile.ModelGatewayHost, slot, ModelGwName) is { Length: > 0 } b) return b;
            if (await Run("tool gateway slot", "network", "connect", "--alias", AgentRunProfile.ToolGatewayHost, slot, ToolGatewayName) is { Length: > 0 } c) return c;
        }

        foreach (var name in new[] { ModelGwName, ReaderName, ToolGatewayName })
        {
            var healthy = false;
            for (var i = 0; i < 60 && !healthy; i++)
            {
                var (_, health, _) = await Docker("inspect", name, "--format", "{{.State.Health.Status}}");
                healthy = health.Trim() == "healthy";
                if (!healthy) await Task.Delay(1000);
            }
            if (!healthy) return $"{name} did not become healthy.";
        }
        return await StartExtrasAsync();
    }

    protected string ModelGwName => N("modelgw");
    public string ReaderName => N("reader");

    protected async Task<string> StartContainer(string name, string[] flags, string image, params string[] command)
    {
        _containers.Add(name);
        var args = new List<string> { "run", "-d", "--name", name };
        args.AddRange(flags);
        args.Add(image);
        args.AddRange(command);
        return await Run($"container {name}", [.. args]);
    }

    protected static string WriteFile(string dir, string name, string content)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        return path;
    }

    /// <summary>What a fixture container recorded (its /__seen), fetched with curl from inside it.</summary>
    public async Task<JsonElement> SeenAsync(string container, int port)
    {
        var (_, o, _) = await Docker("exec", container, "curl", "-s", $"http://localhost:{port}/__seen");
        using var doc = JsonDocument.Parse(o);
        return doc.RootElement.Clone();
    }

    public async Task ScriptAsync(IEnumerable<object> calls)
    {
        var (code, _, err) = await ProcessRunner.RunProcessAsync("docker",
            ["exec", "-i", FakeName, "curl", "-s", "-X", "POST", "--data-binary", "@-", "http://localhost:8080/__script"],
            Directory.GetCurrentDirectory(), 30, CancellationToken.None, stdinData: JsonSerializer.Serialize(calls), agentName: "script");
        if (code != 0) throw new InvalidOperationException("could not script the fake upstream: " + err);
    }

    /// <summary>
    /// The executor (real mount builder, real env file, real tool gateway client talking to the real test gateway), with its
    /// <c>docker run</c> moved from the owner's network to this fixture's. Everything else in the arguments is the executor's own.
    /// </summary>
    public DockerClaudeAgentExecutor Executor(List<string> capturedStdout, string secretsRoot)
    {
        ProcessRunnerDelegate runner = async (exe, args, wd, timeout, ct, stdin, remove, name, inactivity) =>
        {
            var run = args.ToArray();
            if (run.Length > 0 && run[0] == "run")
            {
                // The executor leased a slot (P3-6): the run is on one of this fixture's slot networks, never the shared one.
                var net = Array.IndexOf(run, "--network");
                Assert.Contains(run[net + 1], SlotNames);
            }
            var result = await ProcessRunner.RunProcessAsync(exe, run, wd, timeout, ct, stdin, remove, name, inactivity);
            if (run.Length > 0 && run[0] == "run") lock (capturedStdout) capturedStdout.Add(result.Stdout);
            return result;
        };
        var client = new ToolGatewayClient(
            Options.Create(new ToolGatewayOptions { Container = ToolGatewayName, KeyFile = ToolsKeyFile }), NullLogger<ToolGatewayClient>.Instance);
        var slots = new NetworkSlots(TestProject.Key, ["aiboard-run"],
            new NetworkSlotOptions
            {
                SlotNames = SlotNames, LockDirectory = Path.Combine(Root, "slot-locks"), WaitSeconds = 60,
                ServiceContainers = [ProxyName, ModelGwName, ToolGatewayName],
            },
            logger: NullLogger<NetworkSlots>.Instance);
        return new DockerClaudeAgentExecutor(
            Options.Create(new DockerClaudeAgentOptions { ImageName = ClaudeImage, TimeoutSeconds = 150, RunSecretsRoot = secretsRoot }),
            TestProject.Key, NullLogger<DockerClaudeAgentExecutor>.Instance,
            new DockerClaudeMountBuilder(NullLogger<DockerClaudeMountBuilder>.Instance), runner, egressCheck: null,
            Options.Create(new ModelGatewayOptions { KeyFile = ModelKeyFile }), client, networkSlots: slots);
    }

    public ToolGatewayClient Client() => new(
        Options.Create(new ToolGatewayOptions { Container = ToolGatewayName, KeyFile = ToolsKeyFile }), NullLogger<ToolGatewayClient>.Instance);
}

public sealed class ToolStackTests(ToolStackFixture fx) : IClassFixture<ToolStackFixture>, IDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "aiboard-toolstack-ws-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_work, recursive: true); } catch { }
    }

    private string NewWorkspace()
    {
        // Shaped like GitWorkspaceManager.CreateIsolatedWorkspace makes it: the mount builder and the executor treat it as an isolated folder.
        var ws = Path.Combine(_work, "repo-worktrees", GitWorkspaceManager.IsolatedRunDir, "1-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(ws, ".aiboard", "tasks"));
        File.WriteAllText(Path.Combine(_work, "system.md"), "You research. Use the tools.");
        File.WriteAllText(Path.Combine(ws, ".aiboard", "tasks", "1-research.md"), "# Research\n\nSee http://origin.example.test/page");
        if (!OperatingSystem.IsWindows())
        {
            foreach (var d in Directory.GetDirectories(ws, "*", SearchOption.AllDirectories).Append(ws))
                File.SetUnixFileMode(d, (UnixFileMode)0b111_111_111); // the image user is uid 1000, not the runner's
            File.SetUnixFileMode(Path.Combine(_work, "system.md"), (UnixFileMode)0b110_100_100);
        }
        return ws;
    }

    private static object Call(string tool, object input) => new { name = $"mcp__aiboard__{tool}", input };

    [Fact]
    public async Task RealCli_CallsTheWebTools_ThroughTheGateways_AndNothingGoesThroughTheProxy()
    {
        if (!fx.Available) return;
        await fx.ScriptAsync(
        [
            Call("web_fetch", new { url = "http://origin.example.test/page" }),           // a seed
            Call("web_fetch", new { url = "http://origin.example.test/page2" }),          // a link of the page just fetched
            Call("web_fetch", new { url = "http://invented.example.com/x" }),             // nobody gave it: refused
            Call("web_search", new { query = "audit log append only", count = 3 }),       // through the reader to the fake SearXNG
            Call("web_fetch", new { url = "http://origin.example.test/private/secret" }), // linked, but robots.txt disallows it
        ]);
        var stdouts = new List<string>();
        var ws = NewWorkspace();
        var tools = new ToolRun("run-20261211-9999", TestProject.Key.Id, 1, ["web_search", "web_fetch"], 10, 15,
            ToolSeeds.FromBrief("See http://origin.example.test/page"));
        var context = new AgentExecutionContext("1", "Research", ws, "Research the audit log.", Path.Combine(_work, "system.md"),
            "claude-haiku-4-5-20251001", BuiltInTools: ["Read", "Grep", "Glob"], Tools: tools);

        var result = await fx.Executor(stdouts, Path.Combine(_work, "secrets")).ExecuteAsync(context, CancellationToken.None);

        Assert.True(result.Outcome == AgentOutcome.COMPLETE, result.Detail + "\n" + string.Join("\n", stdouts.Select(s => s[Math.Max(0, s.Length - 1500)..])));

        // the CLI's own init line: our server connected, the allowed tools present, the disallowed one not
        var init = stdouts.SelectMany(s => s.Split('\n')).Where(l => l.Contains("\"subtype\":\"init\"")).Select(l => JsonDocument.Parse(l).RootElement).First();
        Assert.Contains(init.GetProperty("mcp_servers").EnumerateArray(), s => s.GetProperty("name").GetString() == "aiboard" && s.GetProperty("status").GetString() == "connected");
        var toolNames = init.GetProperty("tools").EnumerateArray().Select(t => t.GetString()!).ToList();
        Assert.Contains("mcp__aiboard__web_fetch", toolNames);
        Assert.Contains("mcp__aiboard__web_search", toolNames);
        Assert.DoesNotContain("mcp__aiboard__echo", toolNames);
        Assert.DoesNotContain("Bash", toolNames);
        Assert.DoesNotContain("WebFetch", toolNames);

        // the gateway's log, collected after the container ended through the real `docker exec ... export`
        var export = Assert.Single(tools.Exports);
        var calls = export.Calls.Select(c => (c.Tool, c.Verdict, c.Reason, c.Args)).ToList();
        Assert.Equal(
        [
            ("web_fetch", "allowed", (string?)null, "http://origin.example.test/page"),
            ("web_fetch", "allowed", null, "http://origin.example.test/page2"),
            ("web_fetch", "denied", "no provenance", "http://invented.example.com/x"),
            ("web_search", "allowed", null, "audit log append only"),
            ("web_fetch", "allowed", "reader: blocked by robots.txt", "http://origin.example.test/private/secret"),
        ], calls);
        Assert.All(export.Calls, c => Assert.Equal(1, c.Card));
        Assert.False(export.Leaked);
        var texts = export.Texts.Values.Select(b => System.Text.Encoding.UTF8.GetString(b)).ToList();
        Assert.Contains(texts, t => t.Contains("The audit log lives in one table."));
        Assert.Contains(texts, t => t.Contains("rows are append-only"));
        Assert.DoesNotContain(texts, t => t.Contains("must never be fetched"));
        Assert.Equal(2, export.Calls.Count(c => c.TextSha is not null)); // the two pages the reader returned
        Assert.All(export.Calls.Where(c => c.TextSha is not null), c => Assert.Contains(c.TextSha!, export.Texts.Keys));

        // what the open web saw: GETs with the reader's user agent, no cookie, no credentials; robots honoured
        var origin = (await fx.SeenAsync(fx.OriginName, 8080)).EnumerateArray().ToList();
        Assert.All(origin, r => Assert.Equal("GET", r.GetProperty("method").GetString()));
        Assert.All(origin, r => Assert.Equal("aiboard-research/1", r.GetProperty("ua").GetString()));
        Assert.All(origin, r => { Assert.False(r.GetProperty("hasCookie").GetBoolean()); Assert.False(r.GetProperty("hasAuth").GetBoolean()); });
        var paths = origin.Select(r => r.GetProperty("path").GetString()).ToList();
        Assert.Contains("/robots.txt", paths);
        Assert.Contains("/page", paths);
        Assert.Contains("/page2", paths);
        Assert.DoesNotContain("/private/secret", paths);

        // B12: the tool gateway and the model gateway are reached directly: the proxy never saw either (or the origin)
        var proxied = (await fx.SeenAsync(fx.ProxyName, 3128)).EnumerateArray().Select(r => r.GetRawText()).ToList();
        Assert.DoesNotContain(proxied, p => p.Contains("tool-gw") || p.Contains("model-gw") || p.Contains("origin.example.test"));

        // the agent's workspace never held a repository
        Assert.False(Directory.Exists(Path.Combine(ws, ".git")) || File.Exists(Path.Combine(ws, ".git")));
    }

    [Fact]
    public async Task TheToolGateway_RefusesWhatIsNotAToolToken_FromTheAgentsNetwork()
    {
        if (!fx.Available) return;
        var modelToken = RunToken.Issue(RunTokenKeyFile.Read(fx.ModelKeyFile),
            new RunClaims(RunClaims.ModelAudience, "run-x", 1, "p", "claude", DateTimeOffset.UtcNow.AddMinutes(10)));
        var script =
            "u=http://tool-gw:8080/mcp; b='{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/list\"}'; " +
            "echo none=$(curl -sS -m 10 --noproxy '*' -o /dev/null -w '%{http_code}' -X POST -d \"$b\" $u); " +
            $"echo model=$(curl -sS -m 10 --noproxy '*' -o /dev/null -w '%{{http_code}}' -H 'Authorization: Bearer {modelToken}' -X POST -d \"$b\" $u); " +
            "echo get=$(curl -sS -m 10 --noproxy '*' -o /dev/null -w '%{http_code}' $u); " +
            // the reader and SearXNG are on the tools network only: from the agents network their names do not resolve
            $"echo reader=$(curl -sS -m 5 --noproxy '*' -o /dev/null -w '%{{http_code}}' http://{fx.ReaderName}:8080/healthz 2>&1 | tail -c 40)";
        var (_, o, _) = await ToolStackFixture.Docker("run", "--rm", "--network", fx.AgentsNetwork, "--entrypoint", "sh", fx.ClaudeImage, "-c", script);
        Assert.Contains("none=401", o);
        Assert.Contains("model=401", o);
        Assert.Contains("get=405", o);
        Assert.DoesNotContain("reader=200", o);
    }

    [Fact]
    public async Task TheExecutorsArguments_OfAToolStep_ReachTheRealCli_WithOnlyOurServer()
    {
        if (!fx.Available) return;
        // No model call here: `claude` is started on the agents network without a login and prints its init line first.
        var tools = new ToolRun("run-20261211-8888", TestProject.Key.Id, 1, ["web_fetch"], 5, 5, []);
        tools.Credential = await fx.Client().PrepareAsync(tools, "aiboard-test-tool-init-" + Guid.NewGuid().ToString("N")[..8], TimeSpan.FromMinutes(5), CancellationToken.None);
        var context = new AgentExecutionContext("1", "t", "/workspace", "x", "/mnt/p/system.md", "claude-haiku-4-5-20251001",
            BuiltInTools: ["Read"], Tools: tools);
        var cli = fx.Executor([], Path.Combine(_work, "s")).BuildClaudeArgumentList(context, "/mnt/p/system.md");
        var flags = new List<string>(); // no system prompt file in this probe: nothing is mounted
        for (var i = 0; i < cli.Length; i++)
        {
            if (cli[i] == "--append-system-prompt-file") { i++; continue; }
            flags.Add(cli[i]);
        }
        var run = new List<string>
        {
            "run", "--rm", "-i", "--network", fx.AgentsNetwork, "--read-only", "--tmpfs", "/tmp", "--tmpfs", "/home/agent:exec,uid=1000,gid=1000",
            "-e", "HOME=/home/agent", "-e", $"AIBOARD_TOOL_TOKEN={tools.Credential!.Token}", "-e", "NO_PROXY=localhost,127.0.0.1,tool-gw",
            fx.ClaudeImage, "claude",
        };
        run.AddRange(flags);
        // the first line the CLI prints is the init event; it needs no login
        var (_, o, _) = await ProcessRunner.RunProcessAsync("docker", [.. run], Directory.GetCurrentDirectory(), 60, CancellationToken.None,
            stdinData: "hello", agentName: "init line");
        var initLine = o.Split('\n').FirstOrDefault(l => l.Contains("\"subtype\":\"init\""));
        Assert.NotNull(initLine);
        using var init = JsonDocument.Parse(initLine!);
        var servers = init.RootElement.GetProperty("mcp_servers").EnumerateArray().ToList();
        var ours = Assert.Single(servers);
        Assert.Equal("aiboard", ours.GetProperty("name").GetString());
        Assert.Equal("connected", ours.GetProperty("status").GetString());
        var toolNames = init.RootElement.GetProperty("tools").EnumerateArray().Select(t => t.GetString()!).ToList();
        // our two built-in and MCP tools plus the CLI's own StructuredOutput (from --json-schema): nothing else
        Assert.Equal(["Read", "StructuredOutput", "mcp__aiboard__web_fetch"], toolNames.OrderBy(t => t, StringComparer.Ordinal).ToList());
    }
}

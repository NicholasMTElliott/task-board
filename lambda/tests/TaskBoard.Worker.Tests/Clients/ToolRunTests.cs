using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TaskBoard.RunTokens;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;

namespace TaskBoard.Worker.Tests.Clients;

/// <summary>
/// P3-3, worker side: the tool token and the seed hand-off, the CLI flags and the container settings of a step with web tools, the
/// isolated workspace's mounts, and reading the gateway's call log back. A fake process runner stands in for docker.
/// </summary>
public class ToolRunTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "toolrun-" + Guid.NewGuid().ToString("N"));
    private readonly string _isolated;
    private readonly string _repoWorkspace;

    public ToolRunTests()
    {
        // A path with the isolated-workspace directory in it, like GitWorkspaceManager.CreateIsolatedWorkspace makes.
        _isolated = Path.Combine(_dir, "repo-worktrees", GitWorkspaceManager.IsolatedRunDir, "42-abcd1234");
        _repoWorkspace = Path.Combine(_dir, "repo-worktrees", "aiboard", "42");
        Directory.CreateDirectory(_isolated);
        Directory.CreateDirectory(_repoWorkspace);
        File.WriteAllText(Path.Combine(_dir, "system.md"), "# System");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static byte[] ToolKey() => RunTokenKeyFile.Read(ToolsKey.DefaultPath());

    private static ToolRun Run(string[]? allow = null, params string[] seeds) =>
        new("run-20261211-1234", Helpers.TestProject.Key.Id, 42, allow ?? ["web_search", "web_fetch"], 10, 15, seeds);

    private sealed record Exec(string[] Args, string? Stdin);

    /// <summary>A fake <c>docker</c>: records every call and answers the gateway's seed and export commands.</summary>
    private sealed class FakeDocker
    {
        public List<Exec> Calls { get; } = [];
        public string? ExportText { get; set; }
        public int SeedExit { get; set; }
        public string? SeedAnswerOverride { get; set; }

        public ProcessRunnerDelegate Runner => (exe, args, wd, timeout, ct, stdin, remove, name, inactivity) =>
        {
            lock (Calls) Calls.Add(new Exec(args, stdin));
            if (args.Length > 4 && args[0] == "exec")
            {
                var command = args[Array.IndexOf(args, "/app/aiboard-tool-gw") + 1];
                if (command == "seed")
                {
                    var seeds = ToolToken.CanonicalSeeds((stdin ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries));
                    return Task.FromResult((SeedExit, SeedAnswerOverride ?? ToolToken.SeedsHash(seeds) + "\n", ""));
                }
                if (command == "export")
                    return Task.FromResult((0, args.Contains("--ack") ? "" : ExportText ?? "LOG \nEND\n", ""));
            }
            return Task.FromResult((0, "", ""));
        };
    }

    private static ToolGatewayClient Client(FakeDocker docker, ToolGatewayOptions? options = null) =>
        new(Options.Create(options ?? new ToolGatewayOptions()), NullLogger<ToolGatewayClient>.Instance, docker.Runner);

    // ── token and seeds ──

    [Fact]
    public async Task Prepare_SendsTheModelTokenOnStdinOnly_AndRegistersBothTokensSegments()
    {
        var docker = new FakeDocker();
        var model = "aiboard1." + new string('q', 70) + "." + new string('r', 43);

        var credential = await Client(docker).PrepareAsync(Run(null, "http://seed.example.com/a"), "c-model", TimeSpan.FromMinutes(5), CancellationToken.None, modelToken: model);

        var seed = Assert.Single(docker.Calls);
        Assert.Equal("http://seed.example.com/a\nMODELTOKEN " + model + "\n", seed.Stdin);
        Assert.DoesNotContain(seed.Args, a => a.Contains(model));
        var parts = credential.Token.Split('.');
        Assert.Contains(parts[1], SecretRedactor.Secrets); // payload and MAC of the tool token
        Assert.Contains(parts[2], SecretRedactor.Secrets);
        SecretRedactor.RegisterRollingWithSegments(model);
        Assert.Contains(new string('q', 70), SecretRedactor.Secrets);
        Assert.Contains(new string('r', 43), SecretRedactor.Secrets);
    }

    [Fact]
    public async Task Prepare_HandsTheSeedsOverStdin_AndIssuesAToken_ThatNamesTheContainerAndTheSeedHash()
    {
        var docker = new FakeDocker();
        var run = Run(null, "HTTP://Seed.example.com:80/a#x", "http://seed.example.com/a", "http://127.0.0.1/", "https://other.example.org/b");

        var credential = await Client(docker).PrepareAsync(run, "aiboard-run-x-42-abcd1234", TimeSpan.FromSeconds(600), CancellationToken.None);

        var seed = Assert.Single(docker.Calls);
        Assert.Equal(["exec", "-i", "aiboard-tool-gw", "/app/aiboard-tool-gw", "seed", "aiboard-run-x-42-abcd1234"], seed.Args);
        Assert.Equal("http://seed.example.com/a\nhttps://other.example.org/b\n", seed.Stdin);
        Assert.DoesNotContain(seed.Args, a => a.Contains("seed.example.com"));

        var verdict = ToolToken.Verify(ToolKey(), credential.Token, DateTimeOffset.UtcNow);
        Assert.True(verdict.Ok, verdict.Reason);
        var claims = verdict.Claims!;
        Assert.Equal("run-20261211-1234", claims.Run);
        Assert.Equal("aiboard-run-x-42-abcd1234", claims.Container);
        Assert.Equal(42, claims.Card);
        Assert.Equal(["web_search", "web_fetch"], claims.Tools);
        Assert.Equal((10, 15), (claims.BudgetWebSearch, claims.BudgetWebFetch));
        Assert.Equal(ToolToken.SeedsHash(["http://seed.example.com/a", "https://other.example.org/b"]), claims.SeedsSha);
        Assert.InRange(claims.Exp, DateTimeOffset.UtcNow.AddSeconds(600 + 590), DateTimeOffset.UtcNow.AddSeconds(600 + 610));
        // A tool token is useless where model tokens are checked, and the reverse.
        Assert.Equal(RunToken.WrongAudience, RunToken.Verify(ToolKey(), credential.Token, RunClaims.ModelAudience, DateTimeOffset.UtcNow).Reason);
        Assert.Contains(credential.Token, SecretRedactor.Secrets);
        Assert.DoesNotContain(credential.Token, credential.ToString());
    }

    [Fact]
    public async Task Prepare_WithNoSeeds_StillSendsAnEmptyList_AndTheHashOfNothing()
    {
        var docker = new FakeDocker();
        var credential = await Client(docker).PrepareAsync(Run(), "c1", TimeSpan.FromMinutes(5), CancellationToken.None);
        Assert.Equal("\n", docker.Calls.Single().Stdin);
        Assert.Equal(ToolToken.SeedsHash([]), ToolToken.Verify(ToolKey(), credential.Token, DateTimeOffset.UtcNow).Claims!.SeedsSha);
    }

    [Fact]
    public async Task Prepare_FailsClosed_WhenTheGatewayDoesNotTakeTheSeeds()
    {
        await Assert.ThrowsAsync<ToolGatewayUnavailableException>(() =>
            Client(new FakeDocker { SeedExit = 1 }).PrepareAsync(Run(), "c1", TimeSpan.FromMinutes(5), CancellationToken.None));
        await Assert.ThrowsAsync<ToolGatewayUnavailableException>(() =>
            Client(new FakeDocker { SeedAnswerOverride = "deadbeef\n" }).PrepareAsync(Run(), "c1", TimeSpan.FromMinutes(5), CancellationToken.None));
        await Assert.ThrowsAsync<ToolGatewayUnavailableException>(() =>
            Client(new FakeDocker()).PrepareAsync(Run(), "bad name;rm", TimeSpan.FromMinutes(5), CancellationToken.None));
    }

    [Fact]
    public async Task Prepare_FailsClosed_WhenTheKeyFileIsBroken()
    {
        var broken = Path.Combine(_dir, "broken.key");
        File.WriteAllText(broken, "not a key");
        var ex = await Assert.ThrowsAsync<ToolGatewayUnavailableException>(() =>
            Client(new FakeDocker(), new ToolGatewayOptions { KeyFile = broken }).PrepareAsync(Run(), "c1", TimeSpan.FromMinutes(5), CancellationToken.None));
        Assert.Contains("broken.key", ex.Message);
        Assert.IsAssignableFrom<AgentEnvironmentUnavailableException>(ex); // the card stays in its column, never Error
        var missing = await Assert.ThrowsAsync<ToolGatewayUnavailableException>(() =>
            Client(new FakeDocker(), new ToolGatewayOptions { KeyFile = Path.Combine(_dir, "nope.key") }).PrepareAsync(Run(), "c1", TimeSpan.FromMinutes(5), CancellationToken.None));
        Assert.Contains("nope.key", missing.Message);
    }

    [Fact]
    public void McpConfig_PointsAtTheGateway_AndReadsTheTokenFromTheEnvironment()
    {
        var json = Client(new FakeDocker()).BuildMcpConfig();
        using var doc = JsonDocument.Parse(json);
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty("aiboard");
        Assert.Equal("http", server.GetProperty("type").GetString());
        Assert.Equal("http://tool-gw:8080/mcp", server.GetProperty("url").GetString());
        Assert.Equal("Bearer ${AIBOARD_TOOL_TOKEN}", server.GetProperty("headers").GetProperty("Authorization").GetString());
        Assert.Single(doc.RootElement.GetProperty("mcpServers").EnumerateObject());
    }

    // ── seeds from the brief ──

    [Fact]
    public void Seeds_AreTheUrlsInTheBrief_CanonicalDeduplicatedAndCapped()
    {
        var brief = "Read [the docs](https://docs.example.com/guide). Also http://a.example.com/x?y=1, and https://docs.example.com/guide#top again; " +
                    "skip http://127.0.0.1/ and ftp://x.example.com/f and http://user:pw@h.example.com/. " + string.Join(' ', Enumerable.Range(0, 30).Select(i => $"https://n{i}.example.com/"));
        var seeds = ToolSeeds.FromBrief(brief);
        Assert.Equal("https://docs.example.com/guide", seeds[0]);
        Assert.Equal("http://a.example.com/x?y=1", seeds[1]);
        Assert.Equal(ToolToken.MaxSeeds, seeds.Count);
        Assert.DoesNotContain(seeds, s => s.Contains("127.0.0.1") || s.Contains("user") || s.StartsWith("ftp"));
        Assert.Empty(ToolSeeds.FromBrief(null));
        Assert.Empty(ToolSeeds.FromBrief("no links here"));
    }

    // ── reading the call log back ──

    private static string Line(object o) => JsonSerializer.Serialize(o);

    private static string Export(string container, IEnumerable<string> logLines, IEnumerable<(string Sha, byte[] Bytes)>? texts = null)
    {
        var sb = new StringBuilder();
        sb.Append("LOG ").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Concat(logLines.Select(l => l + "\n"))))).Append('\n');
        foreach (var (sha, bytes) in texts ?? []) sb.Append("TEXT ").Append(sha).Append(' ').Append(Convert.ToBase64String(bytes)).Append('\n');
        sb.Append("END\n");
        return sb.ToString();
    }

    private static object Call(string container, Guid id, string tool = "web_fetch", string verdict = "allowed", string? reason = null, string? sha = null, string? marker = null, string run = "run-20261211-1234") =>
        new { callId = id, t = "2026-12-11T10:00:00Z", run, container, card = 42, project = "p", tool, args = "https://a.example.com/", verdict, reason, status = 200, bytes = 5, textSha = sha, finalUrl = (string?)null, marker };

    [Fact]
    public void Export_ParsesCallsAndTexts_AndDropsEverythingThatDoesNotCheckOut()
    {
        var text = Encoding.UTF8.GetBytes("page text");
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(text));
        var good = Guid.NewGuid();
        var stdout = Export("c1",
        [
            Line(Call("c1", good, sha: sha)),
            Line(Call("other", Guid.NewGuid())),                              // another container's line
            Line(Call("c1", Guid.NewGuid(), verdict: "weird")),                // not allowed/denied
            Line(Call("c1", Guid.NewGuid(), run: "../x")),                     // run id that is not an id
            "not json",
        ],
        [(sha, text), (new string('a', 64), Encoding.UTF8.GetBytes("forged: does not hash to its name"))]);
        stdout += "TEXT zz notbase64!!\nLOG %%%\n";

        var export = ToolGatewayClient.ParseExport("c1", stdout);

        var call = Assert.Single(export.Calls);
        Assert.Equal(good, call.CallId);
        Assert.Equal("web_fetch", call.Tool);
        Assert.Equal(sha, call.TextSha);
        Assert.Equal(text, Assert.Single(export.Texts).Value);
        Assert.Equal(sha, Assert.Single(export.Texts).Key);
        Assert.True(export.SkippedLines >= 5);
        Assert.False(export.Leaked);
    }

    [Fact]
    public void Export_FlagsALeak_FromTheGatewaysMarker()
    {
        var stdout = Export("c1", [Line(Call("c1", Guid.NewGuid(), verdict: "denied", reason: "leak", marker: ToolCallLine.LeakMarker))]);
        Assert.True(ToolGatewayClient.ParseExport("c1", stdout).Leaked);
    }

    [Fact]
    public async Task ExportAndAck_UseDockerExec_AndNeverThrowOnAFailure()
    {
        var docker = new FakeDocker { ExportText = Export("c1", [Line(Call("c1", Guid.NewGuid()))]) };
        var client = Client(docker);
        var export = await client.ExportAsync("c1", CancellationToken.None);
        Assert.Single(export!.Calls);
        await client.AckAsync("c1", CancellationToken.None);
        Assert.Equal(["exec", "aiboard-tool-gw", "/app/aiboard-tool-gw", "export", "c1"], docker.Calls[0].Args);
        Assert.Equal(["exec", "aiboard-tool-gw", "/app/aiboard-tool-gw", "export", "--ack", "c1"], docker.Calls[1].Args);

        var failing = new ToolGatewayClient(Options.Create(new ToolGatewayOptions()), NullLogger<ToolGatewayClient>.Instance,
            (exe, args, wd, timeout, ct, stdin, remove, name, inactivity) => Task.FromResult((1, "", "no such container")));
        // M1: a log that cannot be read is an error, never an empty result (the run's audit trail and leak check depend on it).
        await Assert.ThrowsAsync<ToolLogUnavailableException>(() => failing.ExportAsync("c1", CancellationToken.None));
        await failing.AckAsync("c1", CancellationToken.None); // an ack that fails is only logged
        await Assert.ThrowsAsync<ToolLogUnavailableException>(() => client.ExportAsync("bad;name", CancellationToken.None));

        var throwing = new ToolGatewayClient(Options.Create(new ToolGatewayOptions()), NullLogger<ToolGatewayClient>.Instance,
            (exe, args, wd, timeout, ct, stdin, remove, name, inactivity) => throw new System.ComponentModel.Win32Exception("docker not found"));
        await Assert.ThrowsAsync<ToolLogUnavailableException>(() => throwing.ExportAsync("c1", CancellationToken.None));

        // exit 0 with the end of the export missing = cut off
        var cut = new ToolGatewayClient(Options.Create(new ToolGatewayOptions()), NullLogger<ToolGatewayClient>.Instance,
            (exe, args, wd, timeout, ct, stdin, remove, name, inactivity) => Task.FromResult((0, "LOG \n", "")));
        var ex = await Assert.ThrowsAsync<ToolLogUnavailableException>(() => cut.ExportAsync("c1", CancellationToken.None));
        Assert.Contains("END", ex.Message);
    }

    [Fact]
    public void Export_MergesIntentLinesIntoTheirOutcomes_AndKeepsAnIntentWithNoOutcomeAsNoResult()
    {
        var done = Guid.NewGuid();
        var aborted = Guid.NewGuid();
        string Entry(Guid id, string verdict, string args, int status = 0, int bytes = 0) =>
            Line(new { callId = id, t = "2026-12-11T10:00:00Z", run = "run-x", container = "c1", card = 42, project = "p", tool = "web_fetch", args, verdict, reason = (string?)null, status, bytes });
        var stdout = Export("c1", [
            Entry(done, "intent", "https://a.example.com/"),
            Entry(aborted, "intent", "https://b.example.com/"),
            Entry(done, "allowed", "https://a.example.com/", 200, 77),
        ]);

        var export = ToolGatewayClient.ParseExport("c1", stdout);

        Assert.Equal(2, export.Calls.Count);
        var first = export.Calls[0];
        Assert.Equal((done, "allowed", 200, 77), (first.CallId, first.Verdict, first.Status, first.Bytes));
        var second = export.Calls[1];
        Assert.Equal((aborted, "allowed", "no result"), (second.CallId, second.Verdict, second.Reason));
        Assert.Equal("p", second.Project);
    }

    [Fact]
    public void Export_ReadsTheTruncationMarker_AndCountsSkippedLinesAsIncomplete()
    {
        var plain = ToolGatewayClient.ParseExport("c1", Export("c1", [Line(Call("c1", Guid.NewGuid()))]));
        Assert.False(plain.Incomplete);

        var cut = ToolGatewayClient.ParseExport("c1", Export("c1", [Line(Call("c1", Guid.NewGuid()))]).Replace("END\n", "TRUNC\nEND\n"));
        Assert.True(cut.Truncated);
        Assert.True(cut.Incomplete);

        var skipped = ToolGatewayClient.ParseExport("c1", Export("c1", ["not json"]));
        Assert.True(skipped.Incomplete);
    }

    [Fact]
    public async Task Execute_WhenTheCallLogCannotBeCollected_MarksTheRun_AndStillReturnsTheAgentsResult()
    {
        var failing = new ToolGatewayClient(Options.Create(new ToolGatewayOptions { KeyFile = null }), NullLogger<ToolGatewayClient>.Instance,
            (exe, args, wd, timeout, ct, stdin, remove, name, inactivity) =>
            {
                var command = args[Array.IndexOf(args, "/app/aiboard-tool-gw") + 1];
                if (command == "seed") return Task.FromResult((0, ToolToken.SeedsHash([]) + "\n", ""));
                return Task.FromResult((1, "", "boom")); // export fails
            });
        var executor = Executor((exe, args, wd, timeout, ct, stdin, remove, name, inactivity) =>
            Task.FromResult((0, args[0] == "run" ? Complete() : "", "")), failing, new Egress());
        var run = Run();

        var result = await executor.ExecuteAsync(Context(_isolated, run), CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.NotNull(run.ExportFailure);
        Assert.Empty(run.Exports);
    }

    // ── CLI flags ──

    private static AgentExecutionContext Context(string workspace, ToolRun? tools = null, IReadOnlyDictionary<string, string>? providerParams = null) =>
        new("42", "Test", workspace, "do the thing", "/app/prompts/researcher.md", "claude-haiku-4-5",
            ProviderParams: providerParams, BuiltInTools: ["Read", "Grep"], Tools: tools);

    private DockerClaudeAgentExecutor Executor(ProcessRunnerDelegate? runner = null, ToolGatewayClient? tools = null, IEgressCheck? egress = null, string? secretsRoot = null) =>
        new(Options.Create(new DockerClaudeAgentOptions
            {
                ImageName = "aiboard-test:latest",
                TimeoutSeconds = 30,
                RunSecretsRoot = secretsRoot ?? Path.Combine(_dir, "run-secrets"), // private: never the real staging root
                AdditionalMounts = new Dictionary<string, DockerMount> { ["docs"] = new() { HostPath = "/host/docs", ContainerPath = "/docs", ReadOnly = true } },
                PerformanceVolumes = ["node_modules"],
            }),
            Helpers.TestProject.Key, NullLogger<DockerClaudeAgentExecutor>.Instance,
            new DockerClaudeMountBuilder(NullLogger<DockerClaudeMountBuilder>.Instance), runner, egress,
            Options.Create(new ModelGatewayOptions()), tools);

    [Fact]
    public void Flags_WithoutTools_AreUnchanged()
    {
        var args = Executor().BuildClaudeArgumentList(Context(_repoWorkspace), "/mnt/p/r.md");
        Assert.DoesNotContain("--mcp-config", args);
        var d = Array.IndexOf(args, "--disallowedTools");
        Assert.Equal(["WebFetch", "WebSearch", "--strict-mcp-config"], args[(d + 1)..(d + 4)]);
        Assert.Equal("Read,Grep", args[Array.IndexOf(args, "--allowedTools") + 1]);
    }

    [Fact]
    public async Task Flags_WithTools_AddExactlyOneMcpConfig_AndApproveTheMcpToolsOnly()
    {
        var run = Run(["web_search", "web_fetch"]);
        run.Credential = await Client(new FakeDocker()).PrepareAsync(run, "c1", TimeSpan.FromMinutes(5), CancellationToken.None);

        var args = Executor().BuildClaudeArgumentList(Context(_isolated, run), "/mnt/p/r.md");

        Assert.Equal("Read,Grep", args[Array.IndexOf(args, "--tools") + 1]);
        Assert.Equal("Read,Grep,mcp__aiboard__web_search,mcp__aiboard__web_fetch", args[Array.IndexOf(args, "--allowedTools") + 1]);
        var d = Array.IndexOf(args, "--disallowedTools");
        // The variadic flag ends at the next option; our config follows it, then strictness.
        Assert.Equal(["WebFetch", "WebSearch", "--mcp-config"], args[(d + 1)..(d + 4)]);
        Assert.Equal(run.Credential.McpConfigJson, args[d + 4]);
        Assert.Equal("--strict-mcp-config", args[d + 5]);
        Assert.Single(args, "--mcp-config");
        Assert.DoesNotContain(args, a => a.Contains(run.Credential.Token));
        Assert.Equal("--print", args[^1]);
    }

    [Fact]
    public async Task Flags_WithTools_ButNotPrepared_AddNothing()
    {
        var args = Executor().BuildClaudeArgumentList(Context(_isolated, Run()), "/mnt/p/r.md");
        Assert.DoesNotContain("--mcp-config", args);
        Assert.DoesNotContain(args, a => a.Contains("mcp__"));
        await Task.CompletedTask;
    }

    // ── container settings ──

    [Fact]
    public void DockerArgs_WithTools_KeepTheGatewayOutOfTheProxy()
    {
        var args = Executor().BuildDockerArgumentList("c1", "/host/prompts", ["--print"], null, withTools: true);
        var noProxy = args.Where((a, i) => i > 0 && args[i - 1] == "-e" && a.StartsWith("NO_PROXY=", StringComparison.Ordinal)).Single();
        Assert.Equal("NO_PROXY=localhost,127.0.0.1,model-gw,tool-gw", noProxy);
        var without = Executor().BuildDockerArgumentList("c1", "/host/prompts", ["--print"], null);
        Assert.Contains("NO_PROXY=localhost,127.0.0.1,model-gw", without);
        Assert.DoesNotContain("tool-gw", string.Join(' ', without));
    }

    [Fact]
    public void DockerArgs_OfAnIsolatedWorkspace_MountNoExtras_AndOnlyTheRolesPromptFile()
    {
        var promptFile = Path.Combine(_dir, "system.md");
        var context = new DockerMountContext(
            [new DockerMount { HostPath = _isolated, ContainerPath = DockerMountBuilderBase.WorkspaceMountPoint }],
            new Dictionary<string, string>(), [(_isolated, DockerMountBuilderBase.WorkspaceMountPoint)], []);
        var args = Executor().BuildDockerArgumentList("c1", _dir, ["--print"], context, noRepo: true, hostPromptFile: promptFile);
        var mounts = args.Where((a, i) => i > 0 && args[i - 1] == "-v").ToList();
        // the workspace, and the prompt file alone: not its folder, no operator mount, no dependency-cache volume
        Assert.Equal(2, mounts.Count);
        Assert.EndsWith(":/workspace", mounts[0]);
        Assert.EndsWith("/system.md:/mnt/aiboard/prompts/system.md:ro", mounts[1]);
        Assert.DoesNotContain("/host/docs", string.Join(' ', args));
        Assert.DoesNotContain("node_modules", string.Join(' ', args));

        var normal = Executor().BuildDockerArgumentList("c1", _dir, ["--print"], context);
        Assert.Contains("/host/docs:/docs:ro", normal);
        Assert.Contains(normal, a => a.EndsWith(":/mnt/aiboard/prompts:ro", StringComparison.Ordinal)); // the whole folder, as before
    }

    [Fact]
    public async Task MountBuilder_OfAnIsolatedWorkspace_MountsTheFolderAlone_AndPutsTheToolTokenInTheEnvFile()
    {
        var root = Path.Combine(_dir, "secrets");
        var builder = new DockerClaudeMountBuilder(NullLogger<DockerClaudeMountBuilder>.Instance);
        var credential = new ToolCredential("aiboard1.tool-token-value", "{}");
        await using var context = await builder.BuildAsync(
            _isolated, new DockerClaudeAgentOptions { RunSecretsRoot = root }, CancellationToken.None,
            new RunCredential("aiboard1.model-token-value", "http://model-gw:8080"), credential, noRepo: true);

        Assert.DoesNotContain(context.Mounts, m => m.ContainerPath.Contains(".git") || m.ContainerPath.StartsWith("/repo"));
        Assert.Equal(DockerMountBuilderBase.WorkspaceMountPoint, context.Mounts[0].ContainerPath);
        // The folder alone: ~/.claude is an agent-owned tmpfs from the run profile, not a host mount.
        Assert.Single(context.Mounts);
        Assert.DoesNotContain(context.EnvironmentVariables.Keys, k => k.StartsWith("GIT_", StringComparison.Ordinal));
        Assert.Equal("/home/agent", context.EnvironmentVariables["HOME"]);

        var lines = File.ReadAllText(Assert.Single(context.EnvFiles)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(
            ["CLAUDE_CODE_OAUTH_TOKEN=aiboard1.model-token-value", "ANTHROPIC_BASE_URL=http://model-gw:8080", "AIBOARD_TOOL_TOKEN=aiboard1.tool-token-value"],
            lines);
        Assert.DoesNotContain(context.EnvironmentVariables.Values, v => v.Contains("tool-token"));
    }

    // ── the same for docker-claude-qwen (M3): an untrusted step on Qwen gets the plain folder, the prompt file and no extras ──

    private DockerClaudeQwenAgentExecutor QwenExecutor() =>
        new(Options.Create(new DockerClaudeQwenAgentOptions
            {
                AdditionalMounts = new Dictionary<string, DockerMount> { ["docs"] = new() { HostPath = "/host/docs", ContainerPath = "/docs", ReadOnly = true } },
                PerformanceVolumes = ["node_modules"],
            }),
            Helpers.TestProject.Key, NullLogger<DockerClaudeQwenAgentExecutor>.Instance);

    [Fact]
    public void Qwen_DockerArgs_OfAnIsolatedWorkspace_MountNoExtras_AndOnlyTheRolesPromptFile()
    {
        var promptFile = Path.Combine(_dir, "system.md");
        var context = new DockerMountContext(
            [new DockerMount { HostPath = _isolated, ContainerPath = DockerMountBuilderBase.WorkspaceMountPoint }],
            new Dictionary<string, string>(), [(_isolated, DockerMountBuilderBase.WorkspaceMountPoint)], []);
        var args = QwenExecutor().BuildDockerArgumentList("c1", _dir, ["--print"], context, noRepo: true, hostPromptFile: promptFile);
        var mounts = args.Where((a, i) => i > 0 && args[i - 1] == "-v").ToList();
        Assert.Equal(2, mounts.Count);
        Assert.EndsWith(":/workspace", mounts[0]);
        Assert.EndsWith("/system.md:/mnt/aiboard/prompts/system.md:ro", mounts[1]);
        Assert.DoesNotContain("/host/docs", string.Join(' ', args));
        Assert.DoesNotContain("node_modules", string.Join(' ', args));

        var normal = QwenExecutor().BuildDockerArgumentList("c1", _dir, ["--print"], context);
        Assert.Contains("/host/docs:/docs:ro", normal);
        Assert.Contains(normal, a => a.EndsWith(":/mnt/aiboard/prompts:ro", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Qwen_MountBuilder_OfAnIsolatedWorkspace_MountsTheFolderAlone_WithNoGitEnvironment()
    {
        var builder = new DockerClaudeQwenMountBuilder(NullLogger<DockerClaudeQwenMountBuilder>.Instance);
        await using var context = await builder.BuildAsync(_isolated, new DockerClaudeQwenAgentOptions());
        Assert.DoesNotContain(context.Mounts, m => m.ContainerPath.Contains(".git") || m.ContainerPath.StartsWith("/repo"));
        Assert.Equal(DockerMountBuilderBase.WorkspaceMountPoint, context.Mounts[0].ContainerPath);
        Assert.DoesNotContain(context.EnvironmentVariables.Keys, k => k.StartsWith("GIT_", StringComparison.Ordinal));
        Assert.Contains("ANTHROPIC_BASE_URL", context.EnvironmentVariables.Keys);

        await using var repo = await builder.BuildAsync(_repoWorkspace, new DockerClaudeQwenAgentOptions());
        Assert.Contains("GIT_OPTIONAL_LOCKS", repo.EnvironmentVariables.Keys);
    }

    [Fact]
    public async Task MountBuilder_OfARepoWorkspace_IsUnchanged()
    {
        var builder = new DockerClaudeMountBuilder(NullLogger<DockerClaudeMountBuilder>.Instance);
        await using var context = await builder.BuildAsync(_repoWorkspace, new DockerClaudeAgentOptions { RunSecretsRoot = Path.Combine(_dir, "secrets") });
        Assert.Contains("GIT_OPTIONAL_LOCKS", context.EnvironmentVariables.Keys);
        Assert.Contains("GIT_CONFIG_COUNT", context.EnvironmentVariables.Keys);
    }

    // ── a whole executor call ──

    private sealed class Egress : IEgressCheck
    {
        public int Network, Model, Tools;
        public Task EnsureAsync(bool needsLlmNet, CancellationToken ct) { Network++; return Task.CompletedTask; }
        public Task EnsureModelGatewayAsync(CancellationToken ct) { Model++; return Task.CompletedTask; }
        public Task EnsureToolGatewayAsync(CancellationToken ct) { Tools++; return Task.CompletedTask; }
    }

    private static string Complete() => "{\"type\":\"result\",\"structured_output\":{\"outcome\":\"COMPLETE\",\"detail\":\"ok\"}}";

    [Fact]
    public async Task Execute_PreparesTheTokenBeforeTheContainer_PassesItInTheEnvFile_AndCollectsTheLogAfter()
    {
        var docker = new FakeDocker();
        var egress = new Egress();
        string[]? runArgs = null;
        string? envFile = null;
        var executor = Executor(
            (exe, args, wd, timeout, ct, stdin, remove, name, inactivity) =>
            {
                if (args[0] != "run") return Task.FromResult((0, "", ""));
                runArgs = args;
                envFile = File.ReadAllText(args[Array.IndexOf(args, "--env-file") + 1]);
                // by now the seeds are already at the gateway
                Assert.Contains(docker.Calls, c => c.Args.Contains("seed"));
                Assert.DoesNotContain(docker.Calls, c => c.Args.Contains("export"));
                var container = args[Array.IndexOf(args, "--name") + 1];
                docker.ExportText = Export(container, [Line(Call(container, Guid.NewGuid()))]);
                return Task.FromResult((0, Complete(), ""));
            }, Client(docker), egress);
        var run = Run(null, "https://seed.example.com/");

        var result = await executor.ExecuteAsync(Context(_isolated, run), CancellationToken.None);

        Assert.Equal(AgentOutcome.COMPLETE, result.Outcome);
        Assert.Equal((1, 1, 1), (egress.Network, egress.Model, egress.Tools));

        var container = runArgs![Array.IndexOf(runArgs, "--name") + 1];
        var toolLine = envFile!.Split('\n').Single(l => l.StartsWith("AIBOARD_TOOL_TOKEN=", StringComparison.Ordinal));
        var verdict = ToolToken.Verify(ToolKey(), toolLine["AIBOARD_TOOL_TOKEN=".Length..], DateTimeOffset.UtcNow);
        Assert.True(verdict.Ok, verdict.Reason);
        Assert.Equal(container, verdict.Claims!.Container);
        Assert.Equal(ToolToken.SeedsHash(["https://seed.example.com/"]), verdict.Claims.SeedsSha);
        Assert.DoesNotContain(runArgs, a => a.Contains("aiboard1."));

        // one mcp config, the isolated mounts, the gateway out of the proxy
        Assert.Single(runArgs, "--mcp-config");
        Assert.Equal(0, runArgs.Count(a => a == "/repo/.git"));
        Assert.DoesNotContain(runArgs, a => a.Contains("/repo/.git") || a.Contains("GIT_"));
        Assert.Contains("NO_PROXY=localhost,127.0.0.1,model-gw,tool-gw", runArgs);

        // the call log was collected after the container ended
        Assert.Equal(container, Assert.Single(run.Exports).Container);
        Assert.Single(run.Exports[0].Calls);
    }

    [Fact]
    public async Task Execute_CollectsTheLog_EvenWhenTheRunTimesOut()
    {
        var docker = new FakeDocker();
        var executor = Executor(
            (exe, args, wd, timeout, ct, stdin, remove, name, inactivity) =>
            {
                if (args[0] == "run")
                {
                    var container = args[Array.IndexOf(args, "--name") + 1];
                    docker.ExportText = Export(container, [Line(Call(container, Guid.NewGuid()))]);
                    throw new TimeoutException("too slow");
                }
                return Task.FromResult((0, "", ""));
            }, Client(docker), new Egress());
        var run = Run();

        await Assert.ThrowsAsync<TimeoutException>(() => executor.ExecuteAsync(Context(_isolated, run), CancellationToken.None));

        Assert.Single(run.Exports);
        Assert.Single(run.Exports[0].Calls);
    }

    [Fact]
    public async Task Execute_ADockerFailure_BeforeTheRun_StopsEverythingAndLeaksNothing()
    {
        var docker = new FakeDocker { SeedExit = 1 };
        var launched = false;
        var executor = Executor((exe, args, wd, timeout, ct, stdin, remove, name, inactivity) =>
        {
            launched |= args[0] == "run";
            return Task.FromResult((0, "", ""));
        }, Client(docker), new Egress());

        await Assert.ThrowsAsync<ToolGatewayUnavailableException>(() => executor.ExecuteAsync(Context(_isolated, Run()), CancellationToken.None));
        Assert.False(launched);
    }

    [Fact]
    public async Task Execute_WithoutTheToolClient_RefusesAToolStep()
    {
        var executor = Executor((exe, args, wd, timeout, ct, stdin, remove, name, inactivity) => Task.FromResult((0, Complete(), "")), tools: null, egress: new Egress());
        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(Context(_isolated, Run()), CancellationToken.None));
    }

    [Fact]
    public async Task Execute_AStepWithoutTools_DoesNotTouchTheToolGateway()
    {
        var docker = new FakeDocker();
        var egress = new Egress();
        var executor = Executor((exe, args, wd, timeout, ct, stdin, remove, name, inactivity) => Task.FromResult((0, Complete(), "")), Client(docker), egress);
        await executor.ExecuteAsync(Context(_repoWorkspace), CancellationToken.None);
        Assert.Empty(docker.Calls);
        Assert.Equal(0, egress.Tools);
    }
}

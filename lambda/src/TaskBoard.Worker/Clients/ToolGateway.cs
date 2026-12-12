using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TaskBoard.RunTokens;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// Settings under <c>ToolGateway:</c>. <see cref="Url"/> is where an agent container reaches the gateway; <see cref="Container"/>
/// is the container the worker runs <c>docker exec</c> against (seed lists in, call logs out). <see cref="KeyFile"/> and the other
/// fields are test seams: a real run uses the defaults and <c>AIBOARD_TOOLS_KEY_FILE</c>.
/// </summary>
public sealed class ToolGatewayOptions
{
    public const string SectionName = "ToolGateway";
    public const string DefaultUrl = "http://tool-gw:8080";
    public const string DefaultContainer = "aiboard-tool-gw";

    public string Url { get; set; } = DefaultUrl;
    public string Container { get; set; } = DefaultContainer;
    public string? KeyFile { get; set; }
}

/// <summary>
/// The tool gateway cannot serve this run (key file missing or broken, the gateway not running or not answering its side
/// door). Handled like <see cref="ModelGatewayUnavailableException"/>: the card stays in its column and is retried.
/// </summary>
public sealed class ToolGatewayUnavailableException(string message) : AgentEnvironmentUnavailableException(message);

/// <summary>
/// The tool call log of a container that ran with web tools could not be collected or stored. Not an "unavailable" retry: the
/// run happened and its audit trail is gone, so the run fails (the card goes to Error) and says so on the card.
/// </summary>
public sealed class ToolLogUnavailableException(string message) : InvalidOperationException(message);

/// <summary>The token and the MCP config an agent container gets. Never printed: the token is a credential.</summary>
public sealed record ToolCredential(string Token, string McpConfigJson)
{
    public override string ToString() => "ToolCredential(token withheld)";
}

/// <summary>One line of the gateway's call log, as the worker reads it.</summary>
public sealed record ToolCallLine(
    Guid CallId, DateTimeOffset At, string Run, string Container, long Card, string Tool, string Args,
    string Verdict, string? Reason, int Status, int Bytes, string? TextSha, string? FinalUrl, string? Marker, string Project = "")
{
    /// <summary>The gateway's flag for a call whose arguments held one of the run's own credentials.</summary>
    public const string LeakMarker = "tool_leak";
    public bool Allowed => Verdict == "allowed";
    public bool Leaked => Marker == LeakMarker;
}

/// <summary>What one container's run left at the gateway: its calls and the page texts by sha.</summary>
public sealed record ToolExport(
    string Container, IReadOnlyList<ToolCallLine> Calls, IReadOnlyDictionary<string, byte[]> Texts, int SkippedLines, bool Truncated = false,
    IReadOnlyList<string>? Seeds = null)
{
    /// <summary>The export is not the whole story: lines were dropped as unreadable, or the gateway cut its log at the size cap.</summary>
    public bool Incomplete => SkippedLines > 0 || Truncated;

    public bool Leaked => Calls.Any(c => c.Leaked);
}

/// <summary>
/// What a step with web tools carries into an executor call: who the run is, which tools and how many calls, the seed URLs
/// from the owner's brief. The executor fills <see cref="Credential"/> before the container starts and appends to
/// <see cref="Exports"/> after it ends (also when it timed out or was cancelled); the runner ingests them.
/// </summary>
public sealed class ToolRun(
    string runId, string project, long card, IReadOnlyList<string> allow, int budgetSearch, int budgetFetch, IReadOnlyList<string> seeds)
{
    public string RunId { get; } = runId;
    public string Project { get; } = project;
    public long Card { get; } = card;
    public IReadOnlyList<string> Allow { get; } = allow;
    public int BudgetSearch { get; } = budgetSearch;
    public int BudgetFetch { get; } = budgetFetch;
    public IReadOnlyList<string> Seeds { get; } = seeds;

    /// <summary>Set by the executor for the container it is about to start.</summary>
    public ToolCredential? Credential { get; set; }

    /// <summary>Set by the executor when a container that started with tools left no readable call log (the run must then fail).</summary>
    public string? ExportFailure { get; set; }

    private readonly List<ToolExport> _exports = [];
    public IReadOnlyList<ToolExport> Exports { get { lock (_exports) return [.. _exports]; } }
    public void AddExport(ToolExport export) { lock (_exports) _exports.Add(export); }
    public void ClearExports() { lock (_exports) _exports.Clear(); }
}

/// <summary>Framing of the worker's <c>seed</c> call (stdin): one URL per line, plus an optional line carrying the run's model token.</summary>
internal static class ToolGatewayWire
{
    internal const string ModelTokenPrefix = "MODELTOKEN ";
}

/// <summary>The tool-token signing key file shared with the tool gateway (<c>~/.aiboard/tools.key</c>).</summary>
internal static class ToolsKey
{
    internal const string PathVariable = "AIBOARD_TOOLS_KEY_FILE";

    /// <summary>Test seam: no test reads the owner's key.</summary>
    internal static string? DefaultPathOverride { get; set; }

    internal static string DefaultPath()
    {
        if (DefaultPathOverride is not null) return DefaultPathOverride;
        var fromEnvironment = Environment.GetEnvironmentVariable(PathVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment)) return fromEnvironment;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aiboard", "tools.key");
    }

    /// <summary>Reads the key on every run (a rotated key needs no restart) and registers it with <see cref="SecretRedactor"/>.</summary>
    internal static byte[] Load(string? path = null)
    {
        path ??= DefaultPath();
        try
        {
            var key = RunTokenKeyFile.Read(path);
            SecretRedactor.Register(Base64Url.EncodeToString(key));
            return key;
        }
        catch (OwnerFileException ex)
        {
            throw new ToolGatewayUnavailableException(
                $"The tool-token key file '{path}' cannot be used: {ex.Rule}. " +
                "Fix: pwsh scripts/egress-proxy.ps1 up (creates it when missing). See docs/ToolServices.md.");
        }
    }
}

/// <summary>
/// The worker's side of the tool gateway: issues the per-container token, hands the gateway the seed URLs out of band and
/// collects the call log after the container is gone, all through <c>docker exec</c> on the gateway container (the
/// worker never speaks HTTP to it).
/// </summary>
public sealed partial class ToolGatewayClient(
    Microsoft.Extensions.Options.IOptions<ToolGatewayOptions> options,
    ILogger<ToolGatewayClient> logger,
    ProcessRunnerDelegate? processRunner = null,
    TimeProvider? clock = null)
{
    private const string GatewayExecutable = "/app/aiboard-tool-gw";
    private readonly ToolGatewayOptions _o = options.Value;
    private readonly ProcessRunnerDelegate _run = processRunner ?? ProcessRunner.RunProcessAsync;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_-]{0,127}\z")]
    private static partial Regex ContainerPattern();

    [GeneratedRegex(@"\A[0-9a-f]{64}\z")]
    private static partial Regex ShaPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,128}\z")]
    private static partial Regex RunPattern();

    /// <summary>The MCP config for one run: our server, the token read from the container's environment.</summary>
    internal string BuildMcpConfig() =>
        JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                [RoleTools.ServerName] = new
                {
                    type = "http",
                    url = _o.Url.TrimEnd('/') + "/mcp",
                    headers = new Dictionary<string, string> { ["Authorization"] = "Bearer ${AIBOARD_TOOL_TOKEN}" },
                },
            },
        });

    /// <summary>
    /// Before the container starts: hands the gateway the run's seed URLs (stdin of <c>docker exec</c>, never an argument or a
    /// file in the workspace), then issues the token that names the container, the tools, the budgets and the seeds' hash.
    /// </summary>
    public async Task<ToolCredential> PrepareAsync(ToolRun run, string container, TimeSpan runLimit, CancellationToken ct, string? modelToken = null)
    {
        if (!ContainerPattern().IsMatch(container) || !RunPattern().IsMatch(run.RunId))
            throw new ToolGatewayUnavailableException("The run or container name cannot be used for the tool gateway.");
        var key = ToolsKey.Load(_o.KeyFile);

        var seeds = ToolToken.CanonicalSeeds(run.Seeds);
        var expected = ToolToken.SeedsHash(seeds);
        // The run's model token goes the same way (stdin only): the gateway then scans tool arguments for it too (P3-4, row 5b).
        var stdin = string.Join('\n', seeds) + "\n" + (string.IsNullOrEmpty(modelToken) ? "" : ToolGatewayWire.ModelTokenPrefix + modelToken + "\n");
        var (exit, stdout, stderr) = await Exec(["seed", container], stdin, 30, ct);
        if (exit != 0 || !string.Equals(stdout.Trim(), expected, StringComparison.Ordinal))
            throw new ToolGatewayUnavailableException(
                $"The tool gateway did not take the seed list for this run (exit {exit}{(string.IsNullOrWhiteSpace(stderr) ? "" : ": " + First(stderr))}). " +
                "Check: pwsh scripts/egress-proxy.ps1 status; then up.");

        var expires = _clock.GetUtcNow() + runLimit + TimeSpan.FromMinutes(10);
        var token = ToolToken.Issue(key, new ToolClaims(
            run.RunId, container, run.Card, run.Project, expires, [.. run.Allow], run.BudgetSearch, run.BudgetFetch, expected));
        // The tripwire and the output redaction then catch it in files, events and commits.
        SecretRedactor.RegisterRollingWithSegments(token);
        return new ToolCredential(token, BuildMcpConfig());
    }

    /// <summary>
    /// After the container is gone: reads what the gateway logged for it. A log that cannot be read completely is an error
    /// (<see cref="ToolLogUnavailableException"/>): the run's tool calls are its audit trail and its credential check, so a run
    /// without them is not trusted.
    /// </summary>
    public async Task<ToolExport> ExportAsync(string container, CancellationToken ct)
    {
        if (!ContainerPattern().IsMatch(container)) throw new ToolLogUnavailableException("The container name cannot be used for the tool gateway.");
        string stdout;
        try
        {
            var (exit, output, stderr) = await Exec(["export", container], null, 60, ct);
            if (exit != 0)
            {
                logger.LogWarning("The tool gateway export for {Container} failed (exit {Exit}): {Error}", container, exit, First(stderr));
                throw new ToolLogUnavailableException($"The tool gateway export failed (exit {exit}).");
            }
            stdout = output;
        }
        catch (ToolLogUnavailableException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The tool gateway export for {Container} could not be read", container);
            throw new ToolLogUnavailableException("The tool gateway export could not be read (" + ex.GetType().Name + ").");
        }
        // The last frame is END: anything shorter was cut off on the way.
        if (!stdout.Split('\n').Any(l => l.TrimEnd('\r') == "END"))
            throw new ToolLogUnavailableException("The tool gateway export was cut off (no END frame).");
        return ParseExport(container, stdout);
    }

    /// <summary>
    /// Containers whose call log the gateway still holds and that stopped being written to at least
    /// <paramref name="minAge"/> ago (a worker died before collecting them). Empty on any failure: the sweep is best effort.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListUnackedAsync(TimeSpan minAge, CancellationToken ct)
    {
        try
        {
            var (exit, stdout, _) = await Exec(["list", ((int)minAge.TotalMinutes).ToString(System.Globalization.CultureInfo.InvariantCulture)], null, 30, ct);
            if (exit != 0) return [];
            return stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(n => ContainerPattern().IsMatch(n)).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not list the tool gateway's unacknowledged logs");
            return [];
        }
    }

    /// <summary>Tells the gateway it may delete the container's files (after the worker stored them).</summary>
    public async Task AckAsync(string container, CancellationToken ct)
    {
        if (!ContainerPattern().IsMatch(container)) return;
        try
        {
            var (exit, _, stderr) = await Exec(["export", "--ack", container], null, 30, ct);
            if (exit != 0) logger.LogWarning("The tool gateway ack for {Container} failed (exit {Exit}): {Error}", container, exit, First(stderr));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The tool gateway ack for {Container} failed", container);
        }
    }

    private Task<(int ExitCode, string Stdout, string Stderr)> Exec(string[] command, string? stdin, int timeoutSeconds, CancellationToken ct)
    {
        string[] args = stdin is null
            ? ["exec", _o.Container, GatewayExecutable, .. command]
            : ["exec", "-i", _o.Container, GatewayExecutable, .. command];
        return _run("docker", args, Path.GetTempPath(), timeoutSeconds, ct, stdinData: stdin, agentName: "Tool gateway exec");
    }

    private static string First(string text)
    {
        var line = (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "no output";
        return line.Length > 160 ? line[..160] : line;
    }

    /// <summary>Parses the gateway's framed export (see ToolStore.Export). The input is data from a service the agent can influence: every field is checked.</summary>
    internal static ToolExport ParseExport(string container, string stdout)
    {
        var calls = new List<ToolCallLine>();
        var texts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var skipped = 0;
        var truncated = false;
        IReadOnlyList<string> seeds = [];
        foreach (var raw in stdout.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line == "TRUNC") { truncated = true; continue; }
            if (line.StartsWith("SEEDS ", StringComparison.Ordinal))
            {
                try
                {
                    // The gateway wrote canonical URLs; they are checked again here (the export is data from a service an agent can influence).
                    var text = Encoding.UTF8.GetString(Convert.FromBase64String(line[6..]));
                    seeds = ToolToken.CanonicalSeeds(text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
                }
                catch (FormatException) { skipped++; }
                continue;
            }
            if (line.StartsWith("LOG ", StringComparison.Ordinal))
            {
                string log;
                try { log = Encoding.UTF8.GetString(Convert.FromBase64String(line[4..])); }
                catch (FormatException) { skipped++; continue; }
                foreach (var entry in log.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (TryParseCall(entry, container, out var call)) calls.Add(call);
                    else skipped++;
                }
            }
            else if (line.StartsWith("TEXT ", StringComparison.Ordinal))
            {
                var parts = line.Split(' ', 3);
                if (parts.Length != 3 || !ShaPattern().IsMatch(parts[1])) { skipped++; continue; }
                byte[] bytes;
                try { bytes = Convert.FromBase64String(parts[2]); }
                catch (FormatException) { skipped++; continue; }
                // The sha names the content: a text that does not hash to its name is dropped.
                if (!string.Equals(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), parts[1], StringComparison.Ordinal)) { skipped++; continue; }
                texts[parts[1]] = bytes;
            }
        }
        return new ToolExport(container, MergeIntents(calls), texts, skipped, truncated, seeds);
    }

    /// <summary>
    /// The gateway writes an intent line before a call reaches the reader and an outcome line after (same call id). An outcome
    /// replaces its intent; an intent with no outcome (the call was aborted or the gateway died) is kept as "no result".
    /// </summary>
    private static List<ToolCallLine> MergeIntents(List<ToolCallLine> lines)
    {
        var merged = new List<ToolCallLine>();
        var at = new Dictionary<Guid, int>();
        foreach (var l in lines)
        {
            if (at.TryGetValue(l.CallId, out var i))
            {
                if (l.Verdict != IntentVerdict) merged[i] = l; // the outcome wins, in the intent's place
                continue;
            }
            at[l.CallId] = merged.Count;
            merged.Add(l);
        }
        return merged.Select(l => l.Verdict != IntentVerdict ? l : l with { Verdict = "allowed", Reason = "no result", Status = 0, Bytes = 0 }).ToList();
    }

    private const string IntentVerdict = "intent";

    private static bool TryParseCall(string json, string container, out ToolCallLine call)
    {
        call = null!;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return false;
            string? Str(string name, int max)
            {
                if (!r.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return null;
                var s = v.GetString() ?? "";
                return s.Length > max ? s[..max] : s;
            }
            if (!Guid.TryParse(Str("callId", 64), out var id)) return false;
            if (Str("container", 128) != container) return false;
            var run = Str("run", 128);
            if (run is null || !RunPattern().IsMatch(run)) return false;
            var verdict = Str("verdict", 16);
            if (verdict is not ("allowed" or "denied" or IntentVerdict)) return false;
            var textSha = Str("textSha", 64);
            if (textSha is not null && !ShaPattern().IsMatch(textSha)) textSha = null;
            var marker = Str("marker", 64);
            call = new ToolCallLine(
                id,
                DateTimeOffset.TryParse(Str("t", 40), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : DateTimeOffset.UtcNow,
                run, container,
                r.TryGetProperty("card", out var c) && c.TryGetInt64(out var card) ? card : 0,
                Str("tool", 64) ?? "",
                Str("args", 2048) ?? "",
                verdict, Str("reason", 160),
                r.TryGetProperty("status", out var st) && st.TryGetInt32(out var status) ? status : 0,
                r.TryGetProperty("bytes", out var by) && by.TryGetInt32(out var bytes) ? bytes : 0,
                textSha, Str("finalUrl", 2048), marker, Str("project", 64) ?? "");
            return true;
        }
        catch (JsonException) { return false; }
    }
}

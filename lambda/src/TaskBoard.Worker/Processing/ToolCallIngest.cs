using System.Text;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using TaskBoard.Board.Artifacts;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Processing;

/// <summary>What one step's tool calls came to.</summary>
public sealed record ToolIngestResult(
    int Calls, int Allowed, int Denied, bool Leaked, string? Summary, string? Warning = null, IReadOnlyList<string>? Seeds = null)
{
    public static ToolIngestResult None { get; } = new(0, 0, 0, false, null);

    /// <summary>The summary event's data (A17): the seed URLs the gateway enforced for the run, as a JSON array under <c>seeds</c>. Null when the run had none.</summary>
    public IReadOnlyDictionary<string, string>? SeedData =>
        Seeds is { Count: > 0 } s
            ? new Dictionary<string, string> { ["seeds"] = System.Text.Json.JsonSerializer.Serialize(s) }
            : null;
}

/// <summary>
/// Copies what the tool gateway logged for a step's containers into the database and the artifact store (P3-3), then tells the
/// gateway it may delete its copy. Rows go to <c>tool_call</c> (idempotent on the gateway's call id); every page text goes to the
/// artifact store by sha (for the owner, never handed to a later agent); the return value carries the one summary line list the
/// runner posts as a <c>tool</c> event. Every logged URL and query passes the redactor first: a hit is reported as a leak.
/// </summary>
public sealed class ToolCallIngest(
    NpgsqlDataSource dataSource,
    ProjectKey project,
    FileArtifactStore artifacts,
    ToolGatewayClient gateway,
    ILogger<ToolCallIngest> logger)
{
    public const int MaxSummaryLines = 60;
    public const int MaxSeeds = 20;

    public async Task<ToolIngestResult> IngestAsync(ToolRun run, string cardId, CancellationToken ct)
    {
        var exports = run.Exports;
        if (exports.Count == 0) return ToolIngestResult.None;

        var lines = new List<string>();
        int allowed = 0, denied = 0;
        var leaked = false;
        var truncated = 0;
        var warnings = new List<string>();
        var seeds = new List<string>();

        foreach (var export in exports)
        {
            leaked |= export.Leaked;
            foreach (var seed in export.Seeds ?? [])
            {
                var clean = StripNul(SecretRedactor.Redact(seed));
                if (seeds.Count < MaxSeeds && !seeds.Contains(clean, StringComparer.Ordinal)) seeds.Add(clean);
            }
            if (export.Truncated) warnings.Add("The gateway cut its call log at the size cap: calls after the cut are not recorded.");
            if (export.SkippedLines > 0) warnings.Add($"{export.SkippedLines} line(s) of the call log could not be read and were skipped.");
            var rows = new List<ToolCallLine>();
            foreach (var call in export.Calls)
            {
                var clean = Clean(call);
                if (!string.Equals(clean.Args, call.Args, StringComparison.Ordinal)
                    || !string.Equals(clean.FinalUrl, call.FinalUrl, StringComparison.Ordinal)
                    || !string.Equals(clean.Tool, call.Tool, StringComparison.Ordinal)
                    || !string.Equals(clean.Reason, call.Reason, StringComparison.Ordinal))
                    leaked = true; // the log held a registered credential: what is stored is the redacted copy
                rows.Add(clean);
            }

            // Page texts: stored for the owner, by sha, only those a logged call names. Not on a leak: nothing from this run is kept.
            if (!leaked)
            {
                foreach (var sha in rows.Where(r => r.TextSha is not null).Select(r => r.TextSha!).Distinct(StringComparer.Ordinal))
                {
                    if (!export.Texts.TryGetValue(sha, out var bytes)) continue;
                    await using var stream = new MemoryStream(bytes);
                    var (stored, _) = await artifacts.PutAsync(stream, ct);
                    if (!string.Equals(stored, sha, StringComparison.Ordinal))
                        logger.LogWarning("A page text was stored under {Stored}, not the gateway's name {Sha}", stored, sha);
                }
            }

            await InsertAsync(rows, run, cardId, ct);

            foreach (var r in rows)
            {
                if (r.Allowed) allowed++; else denied++;
                if (lines.Count < MaxSummaryLines) lines.Add(Describe(r));
                else truncated++;
            }
            // The gateway may forget this container now: its calls are in the database and its texts in the store.
            await gateway.AckAsync(export.Container, ct);
        }

        run.ClearExports();
        var warning = warnings.Count == 0 ? null : string.Join(" ", warnings.Distinct());
        if (allowed + denied == 0)
        {
            // A run that was given seed URLs and made no call still says so: the owner sees what it could have started from.
            var none = seeds.Count == 0 ? null : $"Web tools: no calls were made. The run could start from {seeds.Count} URL(s) in the brief.";
            return new ToolIngestResult(0, 0, 0, leaked, none, warning, seeds);
        }

        var sb = new StringBuilder();
        sb.Append($"Web tools: {allowed + denied} call(s), {allowed} allowed, {denied} denied.\n");
        foreach (var l in lines) sb.Append("- ").Append(l).Append('\n');
        if (truncated > 0) sb.Append($"- ... and {truncated} more (see the tool_call rows).\n");
        return new ToolIngestResult(allowed + denied, allowed, denied, leaked, sb.ToString().TrimEnd(), warning, seeds);
    }

    private static ToolCallLine Clean(ToolCallLine c) => c with
    {
        Args = StripNul(SecretRedactor.Redact(c.Args)),
        FinalUrl = c.FinalUrl is null ? null : StripNul(SecretRedactor.Redact(c.FinalUrl)),
        Reason = c.Reason is null ? null : StripNul(SecretRedactor.Redact(c.Reason)),
        Tool = StripNul(SecretRedactor.Redact(c.Tool)),
    };

    private static string StripNul(string s) => s.Contains('\0') ? s.Replace("\0", "") : s;

    /// <summary>One plain-text line of the summary event. Agent-controlled text (a URL, a query) is shown as text only.</summary>
    internal static string Describe(ToolCallLine c)
    {
        var what = c.Tool == "web_search" ? $"web_search \"{c.Args}\"" : $"{c.Tool} {c.Args}".TrimEnd();
        if (!c.Allowed) return $"{what} denied ({c.Reason ?? "refused"})";
        if (c.Reason is { Length: > 0 }) return $"{what} failed: {c.Reason}";
        if (c.Tool == "web_fetch")
        {
            var moved = c.FinalUrl is { Length: > 0 } && c.FinalUrl != c.Args ? $", redirected to {c.FinalUrl}" : "";
            return $"{what} -> {c.Status}, {c.Bytes:N0} chars{moved}";
        }
        return $"{what} -> {c.Bytes:N0} bytes";
    }

    private async Task InsertAsync(IReadOnlyList<ToolCallLine> rows, ToolRun run, string cardId, CancellationToken ct)
    {
        if (rows.Count == 0 || !long.TryParse(cardId, out var card)) return;
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        foreach (var r in rows)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO tool_call (call_id, project_id, card_id, run_id, container, tool, args, verdict, reason, status, bytes, text_sha, created_at_utc)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)
                ON CONFLICT (call_id) DO NOTHING
                """;
            cmd.Parameters.AddWithValue(r.CallId);
            cmd.Parameters.AddWithValue(project.Id);
            cmd.Parameters.AddWithValue(card);
            cmd.Parameters.AddWithValue(run.RunId);
            cmd.Parameters.AddWithValue(r.Container);
            cmd.Parameters.AddWithValue(r.Tool);
            cmd.Parameters.Add(new NpgsqlParameter { Value = JsonSerializer.Serialize(new { value = r.Args }), NpgsqlDbType = NpgsqlDbType.Jsonb });
            cmd.Parameters.AddWithValue(r.Verdict);
            cmd.Parameters.AddWithValue(r.Reason is null ? DBNull.Value : r.Reason);
            cmd.Parameters.AddWithValue(r.Status);
            cmd.Parameters.AddWithValue(r.Bytes);
            cmd.Parameters.AddWithValue(r.TextSha is null ? DBNull.Value : r.TextSha);
            cmd.Parameters.AddWithValue(r.At.UtcDateTime);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
    }
}

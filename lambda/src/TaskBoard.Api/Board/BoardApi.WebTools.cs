using System.Text;
using System.Text.Json;
using Npgsql;
using TaskBoard.Board.Artifacts;

namespace TaskBoard.Api.Board;

/// <summary>
/// One web tool call of a research run (P3-4). <c>Arg</c> is the URL or query the agent chose and <c>Reason</c> the gateway's or
/// reader's code for a refusal; both are agent-controlled text, shown as plain text only, with control and bidi characters
/// removed here. <c>ReasonText</c> says a known code in words (an unknown one is repeated as text). <c>TextSha</c> is set only
/// when the page text is still in the artifact store.
/// </summary>
public sealed record WebCallDto(
    string CallId, string Tool, string Arg, string Verdict, string? Reason, string? ReasonText, int Status, int Bytes, string? TextSha);

/// <summary><c>Seeds</c>: the URLs the gateway let the run start from (from the owner's brief); null when the run did not record them.</summary>
public sealed record WebRunDto(string RunId, DateTimeOffset At, IReadOnlyList<string>? Seeds, IReadOnlyList<WebCallDto> Calls);

public sealed record WebToolsDto(IReadOnlyList<WebRunDto> Runs);

public static partial class BoardApi
{
    public const int MaxWebRuns = 10;
    public const int MaxWebCallsPerRun = 200;

    /// <summary>The most page text the API will serve: the web reader's cap is 40000 characters; the gateway exports at most 200 KB per text.</summary>
    internal const int WebTextMaxBytes = 256 * 1024;

    private static void MapWebTools(RouteGroupBuilder cards)
    {
        // The stored text of a page a research run fetched, only for this card of this project, only if a logged call names the sha.
        cards.MapGet("/{id}/web-text/{sha}", async (string project, string id, string sha, NpgsqlDataSource db, FileArtifactStore store,
            HttpContext http, CancellationToken ct) =>
        {
            // The sha is checked before any SQL or disk access.
            if (!FileArtifactStore.IsSha256(sha)) return Results.NotFound();
            if (!TaskBoard.Board.ProjectSlug.IsValid(project) || !long.TryParse(id, out var card)) return Results.NotFound();
            await using (var cmd = db.CreateCommand("SELECT 1 FROM tool_call WHERE project_id = $1 AND card_id = $2 AND text_sha = $3 LIMIT 1"))
            {
                cmd.Parameters.AddWithValue(project);
                cmd.Parameters.AddWithValue(card);
                cmd.Parameters.AddWithValue(sha);
                if (await cmd.ExecuteScalarAsync(ct) is null) return Results.NotFound();
            }
            await using var stream = store.OpenRead(sha);
            if (stream is null) return Results.NotFound();
            var buffer = new byte[WebTextMaxBytes + 1];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), ct)) > 0) read += n;
            var text = Plain(Encoding.UTF8.GetString(buffer, 0, Math.Min(read, WebTextMaxBytes)), keepLines: true);
            if (read > WebTextMaxBytes) text += "\n[cut: the text is longer than the viewer shows]";

            var h = http.Response.Headers;
            h.CacheControl = "private, no-store";
            h.ContentSecurityPolicy = "default-src 'none'; sandbox";
            h.XContentTypeOptions = "nosniff";
            h.ContentDisposition = "inline";
            return Results.Text(text, "text/plain; charset=utf-8");
        });
    }

    /// <summary>
    /// The web tool calls of a card, newest run first (at most <see cref="MaxWebRuns"/> runs), or null when the card has none.
    /// Project-scoped in SQL. A page text that is no longer in the artifact store has its sha dropped.
    /// </summary>
    internal static async Task<WebToolsDto?> WebToolsAsync(NpgsqlDataSource db, FileArtifactStore store, string project, long card, CancellationToken ct)
    {
        var byRun = new Dictionary<string, (DateTimeOffset At, List<WebCallDto> Calls)>(StringComparer.Ordinal);
        var order = new List<string>();
        await using (var cmd = db.CreateCommand(
            "SELECT call_id, run_id, tool, args->>'value', verdict, reason, status, bytes, text_sha, created_at_utc FROM tool_call " +
            "WHERE project_id = $1 AND card_id = $2 ORDER BY created_at_utc, call_id"))
        {
            cmd.Parameters.AddWithValue(project);
            cmd.Parameters.AddWithValue(card);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var run = r.GetString(1);
                var at = new DateTimeOffset(r.GetDateTime(9), TimeSpan.Zero);
                if (!byRun.TryGetValue(run, out var entry)) { entry = (at, []); byRun[run] = entry; order.Add(run); }
                if (entry.Calls.Count >= MaxWebCallsPerRun) continue;
                var reason = r.IsDBNull(5) ? null : Plain(r.GetString(5), keepLines: false);
                var sha = r.IsDBNull(8) ? null : r.GetString(8);
                if (sha is not null && !ArtifactPresent(store, sha)) sha = null;
                entry.Calls.Add(new WebCallDto(r.GetGuid(0).ToString("D"), Plain(r.GetString(2), false), Plain(r.GetString(3), false), r.GetString(4),
                    reason, reason is null ? null : ReasonText(reason), r.GetInt32(6), r.GetInt32(7), sha));
            }
        }
        if (order.Count == 0) return null;

        // The seeds each run was held to, as the worker recorded them in that run's tool event.
        var seeds = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        await using (var cmd = db.CreateCommand(
            "SELECT e.run_id, e.data->>'seeds' FROM card_event e JOIN board_card c ON c.card_id = e.card_id " +
            "WHERE e.card_id = $2 AND c.project_id = $1 AND e.kind = 'tool' AND e.run_id IS NOT NULL AND e.data ? 'seeds' ORDER BY e.event_id"))
        {
            cmd.Parameters.AddWithValue(project);
            cmd.Parameters.AddWithValue(card);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (r.IsDBNull(1)) continue;
                try
                {
                    var list = JsonSerializer.Deserialize<List<string>>(r.GetString(1));
                    if (list is not null) seeds[r.GetString(0)] = list.Take(20).Select(s => Plain(s, false)).ToList();
                }
                catch (JsonException) { /* an unreadable list counts as not recorded */ }
            }
        }

        return new WebToolsDto(order
            .Select(run => new WebRunDto(run, byRun[run].At, seeds.GetValueOrDefault(run), byRun[run].Calls))
            .OrderByDescending(r => r.At).Take(MaxWebRuns).ToList());
    }

    private static bool ArtifactPresent(FileArtifactStore store, string sha)
    {
        using var s = store.OpenRead(sha);
        return s is not null;
    }

    /// <summary>The known refusal codes in words; anything else (including a reader's own message) is repeated as plain text.</summary>
    internal static string ReasonText(string reason) => reason switch
    {
        "no provenance" => "not from a search result, a fetched page or your brief",
        "invalid url" => "not a plain http(s) URL to a public host name",
        "budget" => "the budget for this run was used up",
        "call cap" => "the call cap for this run was reached",
        "leak" => "the call held a credential and was refused; the run was stopped",
        "not allowed" => "that tool is not allowed in this run",
        "bad arguments" => "the arguments were not usable",
        _ when reason.StartsWith("reader: ", StringComparison.Ordinal) => "the web reader refused it (" + reason["reader: ".Length..] + ")",
        _ => reason,
    };

    /// <summary>Removes C0 and C1 control characters (newline and tab kept when <paramref name="keepLines"/>) and bidirectional controls.</summary>
    internal static string Plain(string text, bool keepLines)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is '\n' or '\t' && keepLines) { sb.Append(ch); continue; }
            if (ch == '\r' && keepLines) continue;
            if (ch < 0x20 || ch is >= (char)0x7F and <= (char)0x9F) continue;
            if (ch is '؜' or '‎' or '‏' or >= '‪' and <= '‮' or >= '⁦' and <= '⁩') continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }
}

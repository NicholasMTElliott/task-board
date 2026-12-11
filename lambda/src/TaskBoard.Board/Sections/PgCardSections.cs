using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using TaskBoard.Board.Claims;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Board.Sections;

/// <summary><see cref="ICardSections"/> over <c>card_section</c> (V36), scoped to <c>DbBoard:Project</c> (every statement joins <c>board_card</c> on <c>project_id</c>).</summary>
public sealed class PgCardSections(
    NpgsqlDataSource dataSource,
    IOptions<DbBoardOptions> options,
    ILogger<PgCardSections> logger) : ICardSections
{
    private readonly DbBoardOptions _options = options.Value;

    private const string TruncationNote = "\n…(truncated)\n";

    private const string Columns =
        "s.section_key, s.content, s.content_hash, s.position, s.updated_by, s.updated_kind, s.source_step, s.updated_at_utc, s.untrusted";

    public async Task<IReadOnlyList<CardSection>> ListAsync(string cardId, CancellationToken ct)
    {
        var id = ParseId(cardId);
        await using var cmd = dataSource.CreateCommand(
            $"""
            SELECT {Columns} FROM card_section s JOIN board_card c ON c.card_id = s.card_id
            WHERE s.card_id = $1 AND c.project_id = $2 ORDER BY s.position, s.section_key
            """);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(_options.Project);
        var list = new List<CardSection>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                list.Add(Read(reader, 0));
        if (list.Count == 0)
        {
            await using var chk = dataSource.CreateCommand("SELECT 1 FROM board_card WHERE card_id = $1 AND project_id = $2");
            chk.Parameters.AddWithValue(id);
            chk.Parameters.AddWithValue(_options.Project);
            if (await chk.ExecuteScalarAsync(ct) is null)
                throw new KeyNotFoundException($"Card #{cardId} not found in project '{_options.Project}'.");
        }
        return list;
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<CardSection>>> ListForCardsAsync(
        IReadOnlyCollection<string> cardIds, CancellationToken ct)
    {
        var result = new Dictionary<string, IReadOnlyList<CardSection>>();
        var byId = new Dictionary<long, string>();
        foreach (var raw in cardIds)
        {
            var id = ParseId(raw);
            byId[id] = raw;
            result[raw] = [];
        }
        if (byId.Count == 0) return result;

        await using var cmd = dataSource.CreateCommand(
            $"""
            SELECT s.card_id, {Columns} FROM card_section s JOIN board_card c ON c.card_id = s.card_id
            WHERE s.card_id = ANY($1) AND c.project_id = $2 ORDER BY s.card_id, s.position, s.section_key
            """);
        cmd.Parameters.Add(new NpgsqlParameter { Value = byId.Keys.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint });
        cmd.Parameters.AddWithValue(_options.Project);
        var lists = new Dictionary<long, List<CardSection>>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var cid = reader.GetInt64(0);
            if (!lists.TryGetValue(cid, out var l)) lists[cid] = l = [];
            l.Add(Read(reader, 1));
        }
        foreach (var (cid, l) in lists) result[byId[cid]] = l;
        return result;
    }

    public async Task<CardSection?> WriteAgentAsync(string cardId, string key, string content, string author,
        string? sourceStep, string? runId, CancellationToken ct, bool untrusted = false)
    {
        var id = ParseId(cardId);
        if (!SectionText.KeyPattern.IsMatch(key))
            throw new ArgumentException($"Section key '{key}' is not valid.", nameof(key));

        var text = (content ?? "").Replace("\0", "");
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = SectionText.Canonicalize(text);
        if (text.Length > SectionText.MaxLength)
        {
            logger.LogWarning("Section '{Key}' on card #{CardId} is {Length} chars; truncated to {Max}.", key, cardId, text.Length, SectionText.MaxLength);
            text = CutToCap(text);
        }

        var fence = ClaimFence.For(id);
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Lock the card row first: a takeover commits before or after this transaction, never between the check and the write.
        string? liveToken;
        await using (var lockCmd = new NpgsqlCommand(
            "SELECT claim_token FROM board_card WHERE card_id = $1 AND project_id = $2 FOR UPDATE", conn, tx))
        {
            lockCmd.Parameters.AddWithValue(id);
            lockCmd.Parameters.AddWithValue(_options.Project);
            await using var lr = await lockCmd.ExecuteReaderAsync(ct);
            if (!await lr.ReadAsync(ct))
                throw new KeyNotFoundException($"Card #{cardId} not found in project '{_options.Project}'.");
            liveToken = lr.IsDBNull(0) ? null : lr.GetString(0);
        }
        if (fence is not null && liveToken != fence.Token)
            throw new ClaimLostException(id);

        CardSection written;
        await using (var cmd = new NpgsqlCommand(
            $"""
            INSERT INTO card_section (card_id, section_key, content, content_hash, position, updated_by, updated_kind, source_step, source_run_id, untrusted)
            VALUES ($1, $2, $3, '', COALESCE((SELECT max(position) + 1 FROM card_section WHERE card_id = $1), 0), $4, 'agent', $5, $6, $7)
            ON CONFLICT (card_id, section_key) DO UPDATE SET
                content = EXCLUDED.content, updated_by = EXCLUDED.updated_by, updated_kind = 'agent',
                source_step = EXCLUDED.source_step, source_run_id = EXCLUDED.source_run_id, updated_at_utc = now(),
                -- sticky: once untrusted, always untrusted
                untrusted = card_section.untrusted OR EXCLUDED.untrusted
            RETURNING {Columns.Replace("s.", "")}
            """, conn, tx))
        {
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(key);
            cmd.Parameters.AddWithValue(text);
            cmd.Parameters.AddWithValue(author);
            cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)sourceStep ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
            cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)runId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
            cmd.Parameters.Add(new NpgsqlParameter { Value = untrusted, NpgsqlDbType = NpgsqlDbType.Boolean });
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            written = Read(reader, 0);
        }
        await tx.CommitAsync(ct);
        return written;
    }

    /// <summary>
    /// The owner edits an existing section (never creates one). One conditional UPDATE: the section must still have
    /// <paramref name="baseHash"/> and the card must not be working (<see cref="CardWorkingRule.NotWorking"/>).
    /// Canonical content equal to the stored content is <c>Unchanged</c> (no write). Throws <see cref="ArgumentException"/>
    /// for blank or over-long content (no truncation for owners).
    /// </summary>
    public async Task<OwnerEditResult> WriteOwnerAsync(string cardId, string key, string content, string baseHash,
        string user, CancellationToken ct)
    {
        var id = ParseId(cardId);
        var text = (content ?? "").Replace("\0", "");
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Section text can't be empty.", nameof(content));
        text = SectionText.Canonicalize(text);
        if (text.Length > SectionText.MaxLength)
            throw new ArgumentException($"Section text is too long. The most it can be is {SectionText.MaxLength} characters.", nameof(content));

        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Lock the project-scoped card row first, then judge "working" on the locked row.
        bool working;
        await using (var lockCmd = new NpgsqlCommand(
            $"SELECT {CardWorkingRule.Working} FROM board_card WHERE card_id = $1 AND project_id = $2 FOR UPDATE", conn, tx))
        {
            lockCmd.Parameters.AddWithValue(id);
            lockCmd.Parameters.AddWithValue(_options.Project);
            var v = await lockCmd.ExecuteScalarAsync(ct);
            if (v is null) return new OwnerEditResult(OwnerEdit.NotFound, null);
            working = v is true;
        }

        CardSection current;
        await using (var sel = new NpgsqlCommand(
            $"SELECT {Columns} FROM card_section s WHERE s.card_id = $1 AND s.section_key = $2", conn, tx))
        {
            sel.Parameters.AddWithValue(id);
            sel.Parameters.AddWithValue(key);
            await using var r = await sel.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return new OwnerEditResult(OwnerEdit.NotFound, null);
            current = Read(r, 0);
        }
        if (working) return new OwnerEditResult(OwnerEdit.Working, null);
        if (current.Content == text) return new OwnerEditResult(OwnerEdit.Unchanged, current);
        if (current.ContentHash != (baseHash ?? "")) return new OwnerEditResult(OwnerEdit.Stale, null);

        CardSection saved;
        await using (var upd = new NpgsqlCommand(
            $"""
            UPDATE card_section SET content = $3, updated_by = $4, updated_kind = 'owner', updated_at_utc = now()
            WHERE card_id = $1 AND section_key = $2
            RETURNING {Columns.Replace("s.", "")}
            """, conn, tx))
        {
            upd.Parameters.AddWithValue(id);
            upd.Parameters.AddWithValue(key);
            upd.Parameters.AddWithValue(text);
            upd.Parameters.AddWithValue(user);
            await using var ur = await upd.ExecuteReaderAsync(ct);
            await ur.ReadAsync(ct);
            saved = Read(ur, 0);
        }
        await tx.CommitAsync(ct);
        return new OwnerEditResult(OwnerEdit.Saved, saved);
    }

    private static string CutToCap(string text)
    {
        var keep = SectionText.MaxLength - TruncationNote.Length;
        var cut = text[..keep];
        if (char.IsHighSurrogate(cut[^1])) cut = cut[..^1];
        return cut.TrimEnd('\n', ' ', '\t') + TruncationNote;
    }

    private static CardSection Read(NpgsqlDataReader r, int o)
    {
        var key = r.GetString(o);
        return new CardSection(key, SectionText.Title(key), r.GetString(o + 1), r.GetString(o + 2), r.GetInt32(o + 3),
            r.GetString(o + 4), r.GetString(o + 5), r.IsDBNull(o + 6) ? null : r.GetString(o + 6),
            new DateTimeOffset(r.GetDateTime(o + 7), TimeSpan.Zero), r.GetBoolean(o + 8));
    }

    private static long ParseId(string cardId) =>
        long.TryParse(cardId.TrimStart('#'), out var id)
            ? id
            : throw new KeyNotFoundException($"Card id '{cardId}' is not a number.");
}

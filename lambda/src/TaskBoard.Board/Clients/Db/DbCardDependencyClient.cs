using Microsoft.Extensions.Options;
using Npgsql;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// <see cref="ICardDependencyClient"/> over <c>board_card_dependency</c> (V26). Both cards must belong
/// to the configured project. <c>IsClosed</c> mirrors <c>board_card.is_closed</c>; satisfaction is
/// otherwise decided by <c>dependencyPolicy.satisfiedColumns</c> against <c>ColumnId</c>.
/// </summary>
public sealed class DbCardDependencyClient(
    NpgsqlDataSource dataSource,
    IOptions<DbBoardOptions> options) : ICardDependencyClient
{
    private readonly string _project = options.Value.Project;

    public Task<IReadOnlyList<CardDependency>> GetBlockersAsync(string cardId, CancellationToken cancellationToken) =>
        QueryAsync("d.blocked_card_id = $1", "d.blocker_card_id", cardId, cancellationToken);

    public Task<IReadOnlyList<CardDependency>> GetBlockedCardsAsync(string cardId, CancellationToken cancellationToken) =>
        QueryAsync("d.blocker_card_id = $1", "d.blocked_card_id", cardId, cancellationToken);

    public async Task AddBlockedByAsync(string blockedCardId, string blockerCardId, CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand(
            """
            INSERT INTO board_card_dependency (blocked_card_id, blocker_card_id)
            SELECT a.card_id, b.card_id FROM board_card a, board_card b
            WHERE a.card_id = $1 AND b.card_id = $2 AND a.project_id = $3 AND b.project_id = $3
            ON CONFLICT DO NOTHING
            """);
        cmd.Parameters.AddWithValue(DbTaskBoardClient.ParseId(blockedCardId));
        cmd.Parameters.AddWithValue(DbTaskBoardClient.ParseId(blockerCardId));
        cmd.Parameters.AddWithValue(_project);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RemoveBlockedByAsync(string blockedCardId, string blockerCardId, CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand(
            """
            DELETE FROM board_card_dependency d USING board_card a
            WHERE d.blocked_card_id = $1 AND d.blocker_card_id = $2 AND a.card_id = d.blocked_card_id AND a.project_id = $3
            """);
        cmd.Parameters.AddWithValue(DbTaskBoardClient.ParseId(blockedCardId));
        cmd.Parameters.AddWithValue(DbTaskBoardClient.ParseId(blockerCardId));
        cmd.Parameters.AddWithValue(_project);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// For every card that others wait on: how many distinct open dependent cards there are. A dependent is open when it is not
    /// closed and its column is not in <paramref name="excludedColumns"/> (terminal, satisfied and backlog columns; compared
    /// case-insensitively). One query for the whole project. Counted whether or not the workflow enforces the policy.
    /// </summary>
    public async Task<IReadOnlyDictionary<long, int>> GetOpenDependentCountsAsync(
        IReadOnlyCollection<string> excludedColumns, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            """
            SELECT d.blocker_card_id, COUNT(DISTINCT d.blocked_card_id)::int
            FROM board_card_dependency d JOIN board_card b ON b.card_id = d.blocked_card_id
            WHERE b.project_id = $1 AND NOT b.is_closed AND NOT (lower(b.column_name) = ANY($2))
            GROUP BY d.blocker_card_id
            """);
        cmd.Parameters.AddWithValue(_project);
        cmd.Parameters.Add(new NpgsqlParameter
        {
            Value = excludedColumns.Select(c => c.ToLowerInvariant()).ToArray(),
            NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Text,
        });
        var result = new Dictionary<long, int>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) result[r.GetInt64(0)] = r.GetInt32(1);
        return result;
    }

    private async Task<IReadOnlyList<CardDependency>> QueryAsync(
        string where, string otherCol, string cardId, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand(
            $"""
            SELECT c.card_id, c.title, c.column_name, c.is_closed
            FROM board_card_dependency d JOIN board_card c ON c.card_id = {otherCol}
            WHERE {where} AND c.project_id = $2
            ORDER BY c.card_id
            """);
        cmd.Parameters.AddWithValue(DbTaskBoardClient.ParseId(cardId));
        cmd.Parameters.AddWithValue(_project);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var deps = new List<CardDependency>();
        while (await r.ReadAsync(ct))
        {
            var closed = r.GetBoolean(3);
            deps.Add(new CardDependency(r.GetInt64(0).ToString(), r.GetString(1), r.GetString(2), closed,
                closed ? "completed" : null));
        }
        return deps;
    }
}

using Npgsql;

namespace TaskBoard.Board.Claims;

/// <summary>
/// One transaction for a write keyed by an attempt or run id. Under a <see cref="ClaimFence"/> the fenced card is
/// locked first (<see cref="CardLock"/>: same token, live lease, working flag still set) and the caller then checks
/// that the id belongs to that card (<see cref="RequireCard"/>), all before anything is written, so a worker that
/// lost its claim writes nothing. With no fence active (owner and API paths) nothing is locked or checked.
/// </summary>
public sealed class FencedScope : IAsyncDisposable
{
    private readonly NpgsqlConnection _conn;
    private bool _done;

    private FencedScope(NpgsqlConnection conn, NpgsqlTransaction tx, ClaimFence? fence)
    {
        _conn = conn;
        Tx = tx;
        Fence = fence;
    }

    public NpgsqlConnection Conn => _conn;
    public NpgsqlTransaction Tx { get; }
    public ClaimFence? Fence { get; }

    public static async Task<FencedScope> OpenAsync(NpgsqlDataSource db, CancellationToken ct)
    {
        var conn = await db.OpenConnectionAsync(ct);
        try
        {
            var tx = await conn.BeginTransactionAsync(ct);
            var fence = ClaimFence.Current;
            if (fence is not null) await CardLock.LockAsync(conn, tx, fence.CardId, ct);
            return new FencedScope(conn, tx, fence);
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    /// <summary>Under a fence, the id's card must be the fenced card; otherwise the write is refused.</summary>
    public void RequireCard(long? actualCardId, string what)
    {
        if (Fence is { } f && actualCardId != f.CardId)
            throw new InvalidOperationException($"{what} does not belong to card #{f.CardId}; nothing was written.");
    }

    public NpgsqlCommand Command(string sql) => new(sql, _conn, Tx);

    public async Task CommitAsync(CancellationToken ct)
    {
        await Tx.CommitAsync(ct);
        _done = true;
    }

    public async ValueTask DisposeAsync()
    {
        if (!_done)
        {
            try { await Tx.RollbackAsync(CancellationToken.None); } catch { /* connection already broken */ }
        }
        await Tx.DisposeAsync();
        await _conn.DisposeAsync();
    }
}

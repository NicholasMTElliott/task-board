using Microsoft.Extensions.Logging;
using Npgsql;

namespace TaskBoard.Board.Clients.Db;

/// <summary>
/// Wakes the worker when a card of its project moves (V32 trigger → <c>pg_notify('aiboard_board', project_id)</c>).
/// Holds one dedicated LISTEN connection and reconnects if it drops. A change that arrives while the worker
/// is busy is remembered (one pending signal), so nothing is missed between waits.
/// </summary>
public sealed class PgBoardChanges(NpgsqlDataSource db, ILogger<PgBoardChanges> logger) : IAsyncDisposable
{
    public const string Channel = "aiboard_board";
    private static readonly TimeSpan Ping = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private string? _project;

    /// <summary>True once the LISTEN is active (changes are being delivered).</summary>
    public bool Listening { get; private set; }

    public void Start(string projectId)
    {
        if (_loop is not null) return;
        _project = projectId;
        _loop = Task.Run(() => LoopAsync(_stop.Token));
    }

    /// <summary>Waits until a card of the project changes or <paramref name="max"/> passes. True if a change woke it.</summary>
    public async Task<bool> WaitAsync(TimeSpan max, CancellationToken ct) => await _signal.WaitAsync(max, ct);

    private void Signal()
    {
        lock (_signal)
            if (_signal.CurrentCount == 0) _signal.Release();
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var conn = await db.OpenConnectionAsync(ct);
                conn.Notification += (_, e) => { if (e.Payload == _project) Signal(); };
                await using (var listen = new NpgsqlCommand($"LISTEN {Channel}", conn))
                    await listen.ExecuteNonQueryAsync(ct);
                Listening = true;
                Signal(); // changes may have happened while (re)connecting
                while (!ct.IsCancellationRequested)
                {
                    if (await conn.WaitAsync(Ping, ct)) continue;
                    await using var ping = new NpgsqlCommand("SELECT 1", conn); // detect a dead connection
                    await ping.ExecuteScalarAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                Listening = false;
                logger.LogWarning(e, "Board change listener lost its connection; retrying in 5s (polling continues)");
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_loop is not null)
        {
            try { await _loop; } catch { /* stopping */ }
        }
        _stop.Dispose();
        _signal.Dispose();
    }
}

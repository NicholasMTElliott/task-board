using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Npgsql;

namespace TaskBoard.Api.Live;

/// <summary>Config section <c>LiveUpdates</c>.</summary>
public sealed class LiveOptions
{
    public const string SectionName = "LiveUpdates";
    public bool Enabled { get; set; } = true;
    /// <summary>Seconds between <c>ping</c> events on an idle stream.</summary>
    public int HeartbeatSeconds { get; set; } = 25;
    /// <summary>A stream ends with <c>bye age</c> after this long (±10% jitter); the browser reconnects.</summary>
    public int MaxStreamMinutes { get; set; } = 30;
    /// <summary>A token with less time left than this gets 204 (no stream).</summary>
    public int MinStreamSeconds { get; set; } = 60;
    /// <summary>Quiet time after the first change before one <c>change</c> frame is written.</summary>
    public int CoalesceMs { get; set; } = 250;
    public int MaxStreams { get; set; } = 100;
    /// <summary>The SSE <c>retry:</c> hint (browser reconnect delay).</summary>
    public int RetryMs { get; set; } = 3000;
    /// <summary>Seconds before the listener reconnects after losing its connection.</summary>
    public int ReconnectSeconds { get; set; } = 5;
    /// <summary>Postgres application_name of the LISTEN connection. Default: unique per process.</summary>
    public string? ListenerName { get; set; }
}

/// <summary>One open stream's pending changes. Add is O(1) and never blocks (it runs on the notify thread).</summary>
public sealed class LiveSubscriber(string project)
{
    public const int MaxPending = 200;

    private readonly object _gate = new();
    private readonly Dictionary<long, bool> _pending = []; // card id -> list changed (false = detail only)
    private bool _reset;
    private bool _down;
    private bool _workers; // the workers list may have changed (V43 trigger, kind W)
    private TaskCompletionSource _signal = NewSignal();

    public string Project { get; } = project;

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when something is pending. Take it, then <see cref="Drain"/>.</summary>
    public Task Signaled { get { lock (_gate) return _signal.Task; } }

    /// <summary>True when only change ids are pending (a coalescing delay is worthwhile).</summary>
    public bool OnlyIds { get { lock (_gate) return !_reset && !_down; } }

    private bool _quota;

    /// <summary>The quota state changed (V44, kind <c>Q</c>): cards waiting on a provider may have started or stopped waiting.</summary>
    public void Quota()
    {
        lock (_gate) { _quota = true; _signal.TrySetResult(); }
    }

    public void Add(long card, bool list)
    {
        lock (_gate)
        {
            if (!_reset)
            {
                _pending[card] = list || (_pending.TryGetValue(card, out var l) && l);
                if (_pending.Count > MaxPending) { _pending.Clear(); _reset = true; }
            }
            _signal.TrySetResult();
        }
    }

    /// <summary>The workers list may have changed. A change that carries only this flag is still a frame.</summary>
    public void AddWorkers() { lock (_gate) { if (!_reset) _workers = true; _signal.TrySetResult(); } }

    /// <summary>The listener is (back) up: data may have been missed, so reconcile. Cancels a pending <c>down</c> (health follows the latest transition).</summary>
    public void Reset() { lock (_gate) { _pending.Clear(); _workers = false; _reset = true; _down = false; _signal.TrySetResult(); } }

    /// <summary>The listener is down. A pending <c>reset</c> stays and is written BEFORE <c>down</c>, so the client ends up down.</summary>
    public void Down() { lock (_gate) { _pending.Clear(); _workers = false; _down = true; _signal.TrySetResult(); } }

    public (bool Down, bool Reset, long[] List, long[] Detail, bool Workers, bool Quota) Drain()
    {
        lock (_gate)
        {
            var r = (_down, _reset,
                _pending.Where(kv => kv.Value).Select(kv => kv.Key).Order().ToArray(),
                _pending.Where(kv => !kv.Value).Select(kv => kv.Key).Order().ToArray(),
                _workers,
                _quota);
            _pending.Clear();
            _down = false;
            _reset = false;
            _workers = false;
            _quota = false;
            _signal = NewSignal();
            return r;
        }
    }
}

/// <summary>
/// Holds the API's one LISTEN connection on <c>aiboard_ui</c> (V39) and fans changes out to open streams by project.
/// The notification handler only records ids; it never awaits a client (a stalled listener would hold up Postgres's
/// shared notify queue for the workers too).
/// </summary>
public sealed class LiveHub : BackgroundService
{
    public const string Channel = "aiboard_ui";

    private readonly LiveOptions _options;
    private readonly string _connectionString;
    private readonly ILogger<LiveHub> _logger;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<LiveSubscriber, byte>> _subscribers = new();
    private int _streams;

    public LiveHub(IOptions<LiveOptions> options, TaskBoard.Board.ResolvedDatabase database, ILogger<LiveHub> logger)
    {
        _options = options.Value;
        _logger = logger;
        ApplicationName = string.IsNullOrWhiteSpace(_options.ListenerName)
            ? $"aiboard-api-live-{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}"
            : _options.ListenerName;
        _connectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString)
        {
            Pooling = false,
            KeepAlive = 10,
            ApplicationName = ApplicationName,
        }.ConnectionString;
    }

    /// <summary>Postgres application_name of this process's LISTEN connection (tests and the e2e harness match on it).</summary>
    public string ApplicationName { get; }

    /// <summary>True while the LISTEN is active (changes are being delivered).</summary>
    public volatile bool Listening;

    public int OpenStreams => Volatile.Read(ref _streams);

    /// <summary>Registers a stream, or returns null when <see cref="LiveOptions.MaxStreams"/> are already open.</summary>
    public LiveSubscriber? TryOpen(string project)
    {
        if (Interlocked.Increment(ref _streams) > _options.MaxStreams)
        {
            Interlocked.Decrement(ref _streams);
            return null;
        }
        var sub = new LiveSubscriber(project);
        _subscribers.GetOrAdd(project, _ => new()).TryAdd(sub, 0);
        return sub;
    }

    public void Close(LiveSubscriber sub)
    {
        if (_subscribers.TryGetValue(sub.Project, out var set) && set.TryRemove(sub, out _))
            Interlocked.Decrement(ref _streams);
    }

    private void Broadcast(Action<LiveSubscriber> act)
    {
        foreach (var set in _subscribers.Values)
            foreach (var sub in set.Keys) act(sub);
    }

    private void OnNotification(string payload)
    {
        // "{project} {card} {L|D}" for cards, "{project} 0 W" for the workers list; anything else is ignored.
        var parts = payload.Split(' ');
        if (parts.Length != 3 || !long.TryParse(parts[1], out var card) || parts[2] is not ("L" or "D" or "W" or "Q")) return;
        if (!_subscribers.TryGetValue(parts[0], out var set)) return;
        if (parts[2] == "W")
        {
            foreach (var sub in set.Keys) sub.AddWorkers();
            return;
        }
        if (parts[2] == "Q") { foreach (var sub in set.Keys) sub.Quota(); return; } // card id is a placeholder (0)
        foreach (var sub in set.Keys) sub.Add(card, parts[2] == "L");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled) return;
        var reconnect = TimeSpan.FromSeconds(Math.Max(1, _options.ReconnectSeconds));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var db = NpgsqlDataSource.Create(_connectionString);
                await using var conn = await db.OpenConnectionAsync(stoppingToken);
                conn.Notification += (_, e) => OnNotification(e.Payload);
                await using (var listen = new NpgsqlCommand($"LISTEN {Channel}", conn))
                    await listen.ExecuteNonQueryAsync(stoppingToken);
                Listening = true;
                Broadcast(s => s.Reset()); // changes may have been missed while the listener was away (or before the first LISTEN: a stream that said live:false)
                while (!stoppingToken.IsCancellationRequested)
                {
                    if (await conn.WaitAsync(TimeSpan.FromSeconds(15), stoppingToken)) continue;
                    await using var ping = new NpgsqlCommand("SELECT 1", conn); // detect a dead connection
                    await ping.ExecuteScalarAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                Listening = false;
                Broadcast(s => s.Down());
                _logger.LogWarning(e, "Live update listener lost its connection; retrying in {Seconds}s (clients poll meanwhile)", reconnect.TotalSeconds);
                try { await Task.Delay(reconnect, stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}

using System.Collections.Concurrent;
using TaskBoard.Board.Resources;

namespace TaskBoard.Worker.Tests.Helpers;

/// <summary>
/// In-memory <see cref="IResourceStore"/> for decorator tests: capacities per resource, live leases without an expiry clock
/// (expiry itself is proven against the real database), switches to make renewals fail, and an event log.
/// </summary>
internal sealed class FakeResourceStore : IResourceStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _capacity = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, string> _leases = [];
    private readonly Dictionary<string, (string Reason, string? Detail)> _external = new(StringComparer.Ordinal);
    public ConcurrentQueue<string> Events { get; } = new();

    /// <summary>Renewals return nothing (every lease looks lost).</summary>
    public bool RenewReturnsNothing { get; set; }
    /// <summary>Renewals throw.</summary>
    public bool RenewThrows { get; set; }
    public int RenewCalls;
    public int AcquireCalls;
    public bool ReleaseThrows { get; set; }

    public FakeResourceStore With(string name, int capacity)
    {
        lock (_gate) _capacity[name] = capacity;
        return this;
    }

    public void SetExternal(string name, string reason, string? detail = null)
    {
        lock (_gate) _external[name] = (reason, detail);
    }

    public void ClearExternal() { lock (_gate) _external.Clear(); }

    public int Live(string name) { lock (_gate) return _leases.Values.Count(n => n == name); }
    public int LiveTotal { get { lock (_gate) return _leases.Count; } }
    public void DropAllLeases() { lock (_gate) _leases.Clear(); }

    public Task<IReadOnlyList<ResourceUpsertResult>> UpsertAsync(IReadOnlyList<ResourceDef> defs, string updatedBy, CancellationToken ct)
    {
        lock (_gate)
            foreach (var d in defs) if (!_capacity.ContainsKey(d.Name) || d.CapacityIsExplicit) _capacity[d.Name] = d.Capacity;
        return Task.FromResult<IReadOnlyList<ResourceUpsertResult>>([]);
    }

    public Task<AcquireResult> TryAcquireAsync(IReadOnlyList<string> names, LeaseOwner owner, TimeSpan ttl, CancellationToken ct)
    {
        Interlocked.Increment(ref AcquireCalls);
        lock (_gate)
        {
            foreach (var name in names.OrderBy(n => n, StringComparer.Ordinal))
            {
                if (!_capacity.TryGetValue(name, out var cap)) throw new InvalidOperationException($"{name} is not registered");
                var held = _leases.Values.Count(n => n == name);
                if (_external.TryGetValue(name, out var ext))
                    return Task.FromResult(AcquireResult.Full(new ResourceBlock(name, held, cap, true, ext.Reason, ext.Detail)));
                if (held >= cap)
                    return Task.FromResult(AcquireResult.Full(new ResourceBlock(name, held, cap, false, null, null)));
            }
            var ids = new List<LeaseHandle>();
            foreach (var name in names)
            {
                var id = Guid.NewGuid();
                _leases[id] = name;
                ids.Add(new LeaseHandle(id, "fake"));
                Events.Enqueue("acquire:" + name);
            }
            return Task.FromResult(AcquireResult.Taken(ids));
        }
    }

    public Task<IReadOnlyList<Guid>> RenewAsync(IReadOnlyList<LeaseHandle> leases, TimeSpan ttl, CancellationToken ct)
    {
        Interlocked.Increment(ref RenewCalls);
        if (RenewThrows) throw new InvalidOperationException("renew failed");
        if (RenewReturnsNothing) return Task.FromResult<IReadOnlyList<Guid>>([]);
        lock (_gate) return Task.FromResult<IReadOnlyList<Guid>>(leases.Select(l => l.Id).Where(_leases.ContainsKey).ToList());
    }

    public Task ReleaseAsync(IReadOnlyList<LeaseHandle> leases, CancellationToken ct)
    {
        if (ReleaseThrows) throw new InvalidOperationException("release failed");
        lock (_gate)
            foreach (var id in leases.Select(l => l.Id))
                if (_leases.Remove(id, out var name)) Events.Enqueue("release:" + name);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ResourceUsage>> PeekAsync(IReadOnlyList<string> names, string host, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<ResourceUsage>>(names.Where(_capacity.ContainsKey).Select(n =>
                new ResourceUsage(n, "custom", "global", _capacity[n], _leases.Values.Count(x => x == n),
                    _external.ContainsKey(n), _external.GetValueOrDefault(n).Reason, _external.GetValueOrDefault(n).Detail)).ToList());
    }

    public Task<int> CleanupAsync(CancellationToken ct) => Task.FromResult(0);

    public ConcurrentDictionary<string, (string Reason, string? Detail, TimeSpan For)> Published { get; } = new();
    public ConcurrentQueue<string> ExternalLog { get; } = new();

    // The fake counts every resource name once, whatever the host: a key "name@host" blocks "name".
    private static string NameOfKey(string key) => ResourceKeys.TryParseHost(key) is { } h ? h.Name : key.StartsWith("g|", StringComparison.Ordinal) ? key[2..] : key;

    public Task SetExternalAsync(string resourceKey, TimeSpan duration, string reason, string? detail, string updatedBy, CancellationToken ct)
    {
        Published[resourceKey] = (reason, detail, duration);
        ExternalLog.Enqueue($"set:{resourceKey}:{reason}");
        lock (_gate) _external[NameOfKey(resourceKey)] = (reason, detail);
        return Task.CompletedTask;
    }

    public Task ClearExternalAsync(string resourceKey, CancellationToken ct)
    {
        Published.TryRemove(resourceKey, out _);
        ExternalLog.Enqueue("clear:" + resourceKey);
        lock (_gate) _external.Remove(NameOfKey(resourceKey));
        return Task.CompletedTask;
    }
}

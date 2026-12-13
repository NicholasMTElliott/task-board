using TaskBoard.Board.Capabilities;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Processing;

/// <summary>Why a worker skips a card without claiming it. Kinds are shown in this order when several apply (A6).</summary>
public enum SelectionHoldKind { Capability, Quota, Resource }

/// <summary>A hold with its reason in plain words (logged once when it begins and once when it ends).</summary>
public sealed record SelectionHold(SelectionHoldKind Kind, string Reason);

/// <summary>
/// One reason a worker may skip a card (P4-2). A gate looks only: it never claims, never writes a claim column, and
/// never takes a side effect (probe slots and leases are taken after selection, by the poller). Gates are peeked in a fixed
/// order by <see cref="SelectionGates"/>; the first hold wins.
/// </summary>
public interface ISelectionGate
{
    /// <summary>Reads whatever the gate needs once per poll cycle. Must not throw for a failing store (keep the last view).</summary>
    Task RefreshAsync(CancellationToken ct);

    /// <summary>The hold for this card in this state, or null.</summary>
    SelectionHold? Evaluate(BoardCard card, WorkflowState state);

    /// <summary>The soonest this gate expects its answer to change on its own, or null.</summary>
    TimeSpan? NextWake { get; }
}

/// <summary>The ordered chain of gates: capability, then quota, then (P4-4) resources.</summary>
public sealed class SelectionGates(IEnumerable<ISelectionGate> gates)
{
    private readonly ISelectionGate[] _gates = gates.ToArray();

    public bool IsEmpty => _gates.Length == 0;

    public async Task RefreshAsync(CancellationToken ct)
    {
        foreach (var g in _gates) await g.RefreshAsync(ct);
    }

    /// <summary>The first hold of any gate, or null.</summary>
    public SelectionHold? Evaluate(BoardCard card, WorkflowState state)
    {
        foreach (var g in _gates)
            if (g.Evaluate(card, state) is { } hold) return hold;
        return null;
    }

    public TimeSpan? NextWake => _gates.Select(g => g.NextWake).Where(w => w is not null).DefaultIfEmpty(null).Min();
}

/// <summary>What this worker can run right now (the registry session's last probe; unknown until the first one).</summary>
public interface IWorkerCapabilitySource
{
    WorkerCapabilities Current { get; }
}

public sealed class FixedCapabilities(WorkerCapabilities caps) : IWorkerCapabilitySource
{
    public WorkerCapabilities Current { get; set; } = caps;
}

public sealed class SessionCapabilities(TaskBoard.Board.Claims.WorkerSession session) : IWorkerCapabilitySource
{
    public WorkerCapabilities Current => session.Reported;
}

/// <summary>
/// This worker's own capabilities against what the card's state needs (<see cref="CapabilitySpecs"/>). In memory, no I/O. A worker
/// that has not reported its capabilities (no probe yet, or a failed one) holds nothing: unknown is allowed. When quota moves a
/// role to its fallback this pickup, the card is judged against the fallback's needs instead of the primary's (H3), so a worker
/// that has Codex but not Claude can take a card whose Claude quota is out; a fallback this worker cannot run does not count.
/// </summary>
public sealed class CapabilityGate(WorkflowConfig config, IWorkerCapabilitySource source, IQuotaGate? quota = null) : ISelectionGate
{
    private readonly Dictionary<string, CapabilityStateSpec> _specs = new(StringComparer.Ordinal);

    public TimeSpan? NextWake => null; // nothing this worker can see changes it; another worker takes the card

    public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;

    private CapabilityStateSpec SpecFor(WorkflowState state)
    {
        if (!_specs.TryGetValue(state.Name, out var spec))
            _specs[state.Name] = spec = CapabilitySpecs.SpecFor(config, state);
        return spec;
    }

    /// <summary>What this worker must meet for this card now: the primary needs, or the fallback's where quota moves a role.</summary>
    public IReadOnlyList<Requirement> NeedsFor(BoardCard? card, WorkflowState state, WorkerCapabilities caps)
    {
        var spec = SpecFor(state);
        if (quota is null || card is null) return spec.Compose();
        return EffectiveNeeds.For(spec, caps,
            canRun => QuotaSpecs.For(config, state, (role, fb) => canRun(fb.Provider, role.Requires ?? [])),
            quota.Snapshot, quota.DecisionFor(card), (card.ColumnEnteredAt ?? DateTimeOffset.MinValue).UtcDateTime).Needs;
    }

    public SelectionHold? Evaluate(BoardCard card, WorkflowState state)
    {
        var caps = source.Current;
        if (caps.IsUnknown) return null;
        var missing = CapabilityMatch.Missing(NeedsFor(card, state, caps), caps);
        return missing.Count == 0 ? null
            : new SelectionHold(SelectionHoldKind.Capability, $"this worker lacks {string.Join(", ", missing)}");
    }

    /// <summary>The refusal a direct <c>--mode agent</c> run prints (A3), or null when this worker can run the card.</summary>
    public string? Refusal(string cardId, WorkflowState state, BoardCard? card = null)
    {
        var caps = source.Current;
        if (caps.IsUnknown) return null;
        var missing = CapabilityMatch.Missing(NeedsFor(card, state, caps), caps);
        if (missing.Count == 0) return null;
        return $"This worker cannot run card #{cardId}: it needs {string.Join(", ", missing.Select(m => $"`{m}`"))}. " +
               $"Capabilities of this worker: {Describe(caps)}.";
    }

    public static string Describe(WorkerCapabilities c) =>
        $"{c.Os}, {c.RamGb} GB RAM, {c.Cpu} CPUs{(c.Gpu is { } g ? $", GPU {g.Name} ({g.VramGb} GB)" : "")}"
        + (c.FlagList.Count > 0 ? $", {string.Join(" ", c.FlagList.Select(f => $"`{f}`"))}" : "");
}

/// <summary>The P4-3 quota hold, behind the same interface. The probe slot is still taken by the poller as its last step.</summary>
public sealed class QuotaSelectionGate(IQuotaGate quota) : ISelectionGate
{
    public TimeSpan? NextWake => quota.NextWake;

    public Task RefreshAsync(CancellationToken ct) => quota.RefreshAsync(ct);

    public SelectionHold? Evaluate(BoardCard card, WorkflowState state)
    {
        if (quota.Evaluate(card, state).Hold is not { } hold) return null;
        return new SelectionHold(SelectionHoldKind.Quota,
            $"{hold.Family} quota is out (next try {hold.NextProbeUtc:u}, policy {hold.Policy})");
    }
}

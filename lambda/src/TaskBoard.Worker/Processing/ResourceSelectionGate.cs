using TaskBoard.Board.Capabilities;
using TaskBoard.Board.Resources;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Processing;

/// <summary>
/// The providers the FIRST executor call of a state may run on (P4-4, M2): the role of its first step, or the candidates of its
/// first slot. Only an agent_run or step_loop state calls an executor at all. The API reads the same list from the JSON
/// (<c>WorkflowColumns</c>); a parity test keeps them equal.
/// </summary>
public static class ResourceSpecs
{
    public static IReadOnlyList<string?> FirstCall(WorkflowConfig config, WorkflowState state)
    {
        if (!string.Equals(state.GateType, GateTypes.AgentRun, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(state.GateType, GateTypes.StepLoop, StringComparison.OrdinalIgnoreCase)) return [];
        if (state.Steps is not { Count: > 0 } steps) return [];
        var step = steps[0];
        var slots = step.GetEffectiveSlots();
        if (slots.Count > 0 && slots[0].Candidates is { Count: > 0 } candidates)
            return candidates.Select(c => (string?)c.Provider).ToList();
        return config.Roles.TryGetValue(step.Role, out var role) ? [role.Provider] : [];
    }

    /// <summary>The largest <c>vram&gt;=N</c> (GB) the state needs, or null.</summary>
    public static int? VramGb(WorkflowConfig config, WorkflowState state) =>
        CapabilitySpecs.For(config, state).Where(r => r.Name == "vram" && r.Min is not null).Select(r => r.Min).DefaultIfEmpty(null).Max();
}

/// <summary>
/// The resource hold of the selection chain (P4-4), last in order: capability, then quota, then resource. A card whose first call
/// needs a Claude, Codex, local-model or GPU slot that is full, or a GPU that something outside the board is using, is skipped
/// without a claim; other cards run. It only looks: one peek per cycle, no lease, no claim, no probe. A state that declares
/// <c>vram&gt;=N</c> is also held while the last GPU sample shows less than N GB free. The GPU is sampled (async, cached) only
/// when a card that needs a gated resource has been seen, never on a timer and never while idle.
/// </summary>
public sealed class ResourceSelectionGate(
    IResourceStore store, WorkflowConfig config, Func<string?, IReadOnlyList<string>> namesFor, IReadOnlyList<string> allNames,
    string host, GpuSignalPublisher? gpu, ILogger logger, TaskBoard.Board.Quota.QuotaAccounts? accounts = null,
    IQuotaGate? quota = null, IWorkerCapabilitySource? capabilities = null) : ISelectionGate
{
    /// <summary>A held card is looked at again at least this often: an outside-use mark can clear with no notify.</summary>
    public static readonly TimeSpan Recheck = TimeSpan.FromSeconds(30);

    private IReadOnlyDictionary<string, ResourceUsage> _usage = new Dictionary<string, ResourceUsage>();
    private readonly Dictionary<string, IReadOnlyList<string?>> _first = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int?> _vram = new(StringComparer.Ordinal);
    private volatile bool _needsGpu;
    private volatile bool _anyHeld;

    public TimeSpan? NextWake => _anyHeld ? Recheck : null;

    public async Task RefreshAsync(CancellationToken ct)
    {
        _anyHeld = false;
        try
        {
            if (_needsGpu && gpu is not null) await gpu.RefreshAsync(ct);
            _needsGpu = false;
            var rows = await store.PeekAsync(allNames, host, ct);
            _usage = rows.ToDictionary(u => u.Name, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep the last view: a failing store must not stop the poller (the run itself still takes its lease).
            logger.LogWarning(ex, "Could not read the resource usage; using the last view");
        }
    }

    private IReadOnlyList<string?> Effective(BoardCard card, WorkflowState state, IReadOnlyList<string?> providers)
    {
        if (quota is null || state.Steps is not { Count: > 0 } steps || steps[0].GetEffectiveSlots().Count > 0) return providers;
        var role = steps[0].Role;
        var caps = capabilities?.Current;
        var spec = QuotaSpecs.For(config, state,
            (r, fb) => caps is null || EffectiveNeeds.CanRunFallback(caps, fb.Provider, r.Requires ?? []));
        var swaps = TaskBoard.Board.Quota.QuotaGate.Swaps(spec, quota.Snapshot, quota.DecisionFor(card),
            (card.ColumnEnteredAt ?? DateTimeOffset.MinValue).UtcDateTime);
        return swaps.TryGetValue(role, out var swap) ? [swap.FallbackProvider] : providers;
    }

    public SelectionHold? Evaluate(BoardCard card, WorkflowState state)
    {
        if (!_first.TryGetValue(state.Name, out var providers))
        {
            _first[state.Name] = providers = ResourceSpecs.FirstCall(config, state);
            _vram[state.Name] = ResourceSpecs.VramGb(config, state);
        }

        // Quota may move the first call's role to its fallback this pickup (substitute policy, or the owner chose it): the slot that
        // matters is the fallback's. A fallback this worker cannot run is not a way out, so it is not counted (the capability gate's rule).
        providers = Effective(card, state, providers);

        if (providers.Any(p => namesFor(p).Any(ResourceMapping.IsGpuGated)) || _vram[state.Name] is not null) _needsGpu = true;

        if (ResourceWait.Evaluate(providers, namesFor, _usage) is { } block)
        {
            _anyHeld = true;
            return new SelectionHold(SelectionHoldKind.Resource, ResourceWait.Describe(block, accounts));
        }

        if (_vram[state.Name] is { } needGb && gpu?.LastFreeMiB is { } freeMiB && freeMiB < needGb * 1024L)
        {
            _anyHeld = true;
            return new SelectionHold(SelectionHoldKind.Resource,
                $"the GPU has {freeMiB / 1024.0:F1} GB of video memory free, the card needs {needGb} GB");
        }
        return null;
    }
}

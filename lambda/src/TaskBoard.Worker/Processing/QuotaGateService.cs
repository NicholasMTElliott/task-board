using TaskBoard.Board.Capabilities;
using TaskBoard.Board.Quota;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Processing;

/// <summary>The probe slots a pickup took: <see cref="Won"/> false = another run holds one, so skip the card.</summary>
public sealed record QuotaProbes(bool Won, IReadOnlyDictionary<string, DateTime> Episodes)
{
    public static readonly QuotaProbes None = new(true, new Dictionary<string, DateTime>());
}

/// <summary>
/// What the poller asks about quota (P4-3): is this card held, which probe slots does it take, when to wake. The snapshot and
/// the owner decisions are read once per poll cycle. Quota is selection input only; it never touches a claim.
/// </summary>
public interface IQuotaGate
{
    /// <summary>Reads the quota rows and the owner's decisions for the cycle.</summary>
    Task RefreshAsync(CancellationToken ct);

    /// <summary>Whether a card may run now, and what the owner chose for it.</summary>
    QuotaVerdict Evaluate(BoardCard card, WorkflowState state);

    /// <summary>Takes the probe slot of every probe-open family the card's primary roles draw on.</summary>
    Task<QuotaProbes> TryTakeProbesAsync(BoardCard card, WorkflowState state, QuotaVerdict verdict, CancellationToken ct);

    /// <summary>Gives the slots back (idempotent).</summary>
    Task ReleaseProbesAsync(QuotaProbes probes, CancellationToken ct);

    /// <summary>
    /// Decides, at the start of a run and under its claim, which roles run on a fallback this pickup: roles with policy
    /// <c>substitute</c> whose provider is blocked, and every role of a family the owner chose to substitute (that decision is
    /// consumed here, fenced by the claim). Reads fresh quota state.
    /// </summary>
    Task<QuotaRunPlan> PlanRunAsync(BoardCard card, WorkflowState state, string runId, CancellationToken ct);

    /// <summary>The soonest an out account becomes probe-open, or null.</summary>
    TimeSpan? NextWake { get; }

    /// <summary>The snapshot of the last refresh.</summary>
    QuotaSnapshot Snapshot { get; }

    /// <summary>The owner's latest decision for the card as of the last refresh (P4-2: what a substituted card needs from a machine).</summary>
    QuotaDecisionView? DecisionFor(BoardCard card) => null;
}

/// <summary>One role that runs on its fallback this pickup. <see cref="Role"/> is the effective role (provider, model, later fallbacks).</summary>
public sealed record QuotaSwap(string RoleKey, WorkflowRole Role, string FromProvider, string ToProvider, string Reason);

/// <summary>
/// The roles of one run that quota moved to a fallback (P4-3). Nothing else about the run changes: the effective role is a
/// plain <see cref="WorkflowRole"/>, so the rerun hash, the executor choice and <c>step_result.provider</c> all follow it.
/// </summary>
public sealed class QuotaRunPlan(IReadOnlyDictionary<string, QuotaSwap> swaps)
{
    public static readonly QuotaRunPlan None = new(new Dictionary<string, QuotaSwap>());

    private static readonly AsyncLocal<QuotaRunPlan?> Slot = new();

    public IReadOnlyDictionary<string, QuotaSwap> Swaps { get; } = swaps;

    public bool IsEmpty => Swaps.Count == 0;

    public const string HeldMessage = "Held: its provider's quota is out and no fallback can run on this worker. Nothing was run.";

    /// <summary>
    /// Quota changed between selection and this plan (the account went out, the policy is `wait`, every fallback is out or this
    /// worker can run none): the card has no way to run here now. The caller returns a held result without executing anything, so
    /// the claim is released; the card is selected again when something changes.
    /// </summary>
    public bool IsHeld { get; private init; }

    public static QuotaRunPlan Held() => new(new Dictionary<string, QuotaSwap>()) { IsHeld = true };

    /// <summary>The plan of the run this flow belongs to; <see cref="None"/> outside a run.</summary>
    public static QuotaRunPlan Current => Slot.Value ?? None;

    public static IDisposable Enter(QuotaRunPlan plan)
    {
        var previous = Slot.Value;
        Slot.Value = plan;
        return new Restore(previous);
    }

    public WorkflowRole Effective(string roleKey, WorkflowRole role) =>
        Swaps.TryGetValue(roleKey, out var s) ? s.Role : role;

    private sealed class Restore(QuotaRunPlan? previous) : IDisposable
    {
        public void Dispose() => Slot.Value = previous;
    }
}

public sealed class QuotaGateService(
    WorkflowConfig config,
    PgHarnessQuota store,
    PgQuotaDecisions decisions,
    QuotaAccounts accounts,
    ProjectKey project,
    ILogger<QuotaGateService> logger,
    IWorkerCapabilitySource? capabilities = null) : IQuotaGate
{
    /// <summary>How long a taken slot lasts before the run extends it.</summary>
    public static readonly TimeSpan SelectionLease = TimeSpan.FromMinutes(10);

    private readonly IReadOnlyList<string> _families = QuotaSpecs.Families(config);
    private readonly Dictionary<string, QuotaStateSpec> _specs = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, QuotaDecisionView> _decisions = new Dictionary<string, QuotaDecisionView>();

    public QuotaSnapshot Snapshot { get; private set; } = QuotaSnapshot.Empty;

    public TimeSpan? NextWake
    {
        get
        {
            var soonest = Snapshot.ByFamily.Values
                .Where(s => s.Status == QuotaStatus.Out && s.NextProbeInSeconds is > 0)
                .Select(s => s.NextProbeInSeconds!.Value).DefaultIfEmpty(-1).Min();
            return soonest > 0 ? TimeSpan.FromSeconds(soonest + 1) : null;
        }
    }

    private WorkerCapabilities? _specCaps;

    private QuotaStateSpec SpecFor(WorkflowState state) =>
        QuotaSpecs.For(config, state, capabilities is null ? null : CanRunFallback);

    /// <summary>
    /// P4-2 (H3): whether this worker can run a role's fallback (the fallback provider's implicit requirements plus the role's
    /// <c>requires</c>). A worker whose capabilities are unknown can run anything.
    /// </summary>
    private bool CanRunFallback(WorkflowRole role, RoleFallback fallback)
    {
        var caps = capabilities?.Current;
        if (caps is null || caps.IsUnknown) return true;
        return CapabilityMatch.Missing(Requirements.Compose([fallback.Provider], [role.Requires], stepLoop: false), caps).Count == 0;
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        // A new capability probe result can change which fallbacks this worker may use.
        if (capabilities is not null && !ReferenceEquals(_specCaps, capabilities.Current))
        {
            _specs.Clear();
            _specCaps = capabilities.Current;
        }
        if (_families.Count == 0) return;
        try
        {
            var snap = await store.LoadAsync(_families, accounts, ct);
            var dec = snap.IsEmpty
                ? new Dictionary<string, QuotaDecisionView>()
                : await decisions.LoadLatestAsync(project.Id, null, ct);
            (Snapshot, _decisions) = (snap, dec);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A failing store must not stop the worker: keep the last view (a held card stays held, others run).
            logger.LogWarning(ex, "Quota: could not read the quota state; using the last one");
        }
    }

    public QuotaDecisionView? DecisionFor(BoardCard card) => _decisions.GetValueOrDefault(card.Id);

    public QuotaVerdict Evaluate(BoardCard card, WorkflowState state)
    {
        if (Snapshot.IsEmpty) return QuotaVerdict.Free;
        if (!_specs.TryGetValue(state.Name, out var spec))
            _specs[state.Name] = spec = SpecFor(state);
        _decisions.TryGetValue(card.Id, out var decision);
        return QuotaGate.Evaluate(spec, Snapshot, decision, (card.ColumnEnteredAt ?? DateTimeOffset.MinValue).UtcDateTime);
    }

    public async Task<QuotaProbes> TryTakeProbesAsync(BoardCard card, WorkflowState state, QuotaVerdict verdict, CancellationToken ct)
    {
        if (Snapshot.IsEmpty) return QuotaProbes.None;
        var spec = _specs.TryGetValue(state.Name, out var s) ? s : (_specs[state.Name] = SpecFor(state));
        var open = spec.Roles.Where(r => !r.Chain && r.Families.Count == 1 && r.Use != "merge").Select(r => r.Families[0]).Distinct()
            .Where(f => Snapshot.Status(f) == QuotaStatus.ProbeFree && !verdict.OwnerSubstitute.Contains(f)).ToList();
        if (open.Count == 0) return QuotaProbes.None;

        var taken = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var family in open)
        {
            DateTime? episode;
            try { episode = await store.TryTakeProbeAsync(family, accounts.For(family), SelectionLease, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Quota: could not take the {Family} probe slot", family);
                episode = null;
            }
            if (episode is null)
            {
                var partial = new QuotaProbes(false, taken);
                await ReleaseProbesAsync(partial, CancellationToken.None);
                return new QuotaProbes(false, new Dictionary<string, DateTime>());
            }
            taken[family] = episode.Value;
        }
        return new QuotaProbes(true, taken);
    }

    public async Task<QuotaRunPlan> PlanRunAsync(BoardCard card, WorkflowState state, string runId, CancellationToken ct)
    {
        if (_families.Count == 0) return QuotaRunPlan.None;
        await RefreshAsync(ct);
        if (Snapshot.IsEmpty) return QuotaRunPlan.None;

        if (!_specs.TryGetValue(state.Name, out var spec))
            _specs[state.Name] = spec = SpecFor(state);
        // This run's own probe slot is not "taken by someone else": the run IS the probe, so its family runs on the primary
        // (no swap, no decision consumed). Otherwise a `substitute` role would never probe and the account would never come back.
        // Owned only for the CURRENT episode: if quota cleared and went out again (a new episode that someone else probes), a stale
        // slot from the old one is not this run's probe. Compared to the microsecond, like the owner's decisions (Postgres precision).
        var current = Snapshot;
        var snap = current.WithProbeHeld(f => QuotaProbeScope.Episode(f) is { } held
            && current.ByFamily.TryGetValue(f, out var st) && st.OutSinceUtc is { } since && Math.Abs((held - since).Ticks) < 10);
        _decisions.TryGetValue(card.Id, out var latest);
        var entered = (card.ColumnEnteredAt ?? DateTimeOffset.MinValue).UtcDateTime;
        var verdict = QuotaGate.Evaluate(spec, snap, latest, entered);

        // A fresh hold means quota changed after selection (or no fallback is usable on this worker, H3): run nothing, the caller
        // releases the claim. `snap` already treats this run's own probe slot as ProbeFree, so a probe run is never held.
        if (verdict.Hold is not null) return QuotaRunPlan.Held();

        // The owner's "use the alternative" is consumed here, under the claim: a worker that lost the card consumes nothing.
        var owner = verdict.OwnerSubstitute;
        if (owner.Count > 0)
        {
            var consumed = false;
            if (_decisions.TryGetValue(card.Id, out var d) && long.TryParse(card.Id, out var cardId)
                && TaskBoard.Board.Claims.ClaimFence.For(cardId) is { } fence)
            {
                try { consumed = await decisions.ConsumeAsync(d.DecisionId, cardId, fence.Token, runId, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Quota: could not consume the owner's decision for card {CardId}", card.Id);
                }
            }
            if (!consumed) owner = new HashSet<string>();
        }

        var swaps = new Dictionary<string, QuotaSwap>(StringComparer.Ordinal);
        // Only main roles are swapped; an evaluator falls back by itself under `substitute`, a merge resolver is not swapped.
        foreach (var role in spec.Roles.Where(r => !r.Chain && r.Families.Count == 1 && r.Use == "main"))
        {
            if (swaps.ContainsKey(role.Name) || !config.Roles.TryGetValue(role.Name, out var wf)) continue;
            var family = role.Families[0];
            var reason = owner.Contains(family) ? "owner"
                : QuotaGate.SubstitutesByPolicy(role, snap) ? "policy" : null;
            if (reason is null) continue;

            var fallbacks = wf.Fallbacks ?? [];
            var index = fallbacks.FindIndex(f =>
                QuotaFamily.Of(f.Provider) is var ff && ff != family && (ff is null || !snap.Blocked(ff)) && CanRunFallback(wf, f));
            if (index < 0) continue;
            var fb = fallbacks[index];
            var effective = wf with
            {
                Provider = fb.Provider,
                Model = string.IsNullOrWhiteSpace(fb.Model) ? wf.Model : fb.Model,
                Fallbacks = fallbacks.Skip(index + 1).ToList(),
                SubstitutedParams = fb.ProviderParams,
            };
            swaps[role.Name] = new QuotaSwap(role.Name, effective, wf.Provider, fb.Provider, reason);
        }
        return swaps.Count == 0 ? QuotaRunPlan.None : new QuotaRunPlan(swaps);
    }

    public async Task ReleaseProbesAsync(QuotaProbes probes, CancellationToken ct)
    {
        foreach (var (family, episode) in probes.Episodes)
        {
            try { await store.ReleaseProbeAsync(family, accounts.For(family), episode, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Quota: could not release the {Family} probe slot (it expires on its own)", family);
            }
        }
    }
}

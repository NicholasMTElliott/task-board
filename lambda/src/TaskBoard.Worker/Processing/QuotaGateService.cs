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

    /// <summary>The soonest an out account becomes probe-open, or null.</summary>
    TimeSpan? NextWake { get; }

    /// <summary>The snapshot of the last refresh.</summary>
    QuotaSnapshot Snapshot { get; }
}

public sealed class QuotaGateService(
    WorkflowConfig config,
    PgHarnessQuota store,
    PgQuotaDecisions decisions,
    QuotaAccounts accounts,
    ProjectKey project,
    ILogger<QuotaGateService> logger) : IQuotaGate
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

    public async Task RefreshAsync(CancellationToken ct)
    {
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

    public QuotaVerdict Evaluate(BoardCard card, WorkflowState state)
    {
        if (Snapshot.IsEmpty) return QuotaVerdict.Free;
        if (!_specs.TryGetValue(state.Name, out var spec))
            _specs[state.Name] = spec = QuotaSpecs.For(config, state);
        _decisions.TryGetValue(card.Id, out var decision);
        return QuotaGate.Evaluate(spec, Snapshot, decision, (card.ColumnEnteredAt ?? DateTimeOffset.MinValue).UtcDateTime);
    }

    public async Task<QuotaProbes> TryTakeProbesAsync(BoardCard card, WorkflowState state, QuotaVerdict verdict, CancellationToken ct)
    {
        if (Snapshot.IsEmpty) return QuotaProbes.None;
        var spec = _specs.TryGetValue(state.Name, out var s) ? s : (_specs[state.Name] = QuotaSpecs.For(config, state));
        var open = spec.Roles.Where(r => !r.Chain && r.Families.Count == 1).Select(r => r.Families[0]).Distinct()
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

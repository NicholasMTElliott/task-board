using System.Security.Claims;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Board.Capabilities;
using TaskBoard.Board.Quota;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Api.Board;

/// <summary>
/// Why a card waits for quota (P4-3), server-computed by the same pure rule the worker uses (<see cref="QuotaGate"/>).
/// <c>NextTryAt</c> is the reset when the CLI said, else the next probe. <c>Episode</c> goes back with a decision so a stale page is refused.
/// </summary>
public sealed record WaitDto(string Reason, string Family, string Provider, DateTimeOffset? ResetsAt, DateTimeOffset? NextTryAt,
    string? LimitType, string Policy, bool NeedsOwner, bool CanSubstitute, string? SubstituteProvider, string? Decided, string Episode,
    // P4-2 (reason "capability"): what the closest live worker still lacks, as the requirement texts, and how many workers run.
    IReadOnlyList<string>? Missing = null, int Workers = 0,
    // P4-4 (reason "resource"): which slot is full, who holds it, whether something outside the board is using it.
    ResourceWaitDto? Resource = null);

/// <summary>A full Claude/Codex/local-model slot, or a GPU in use outside the board. <c>HeldBy</c>: up to three cards of THIS project;
/// <c>OtherHolders</c> counts the rest (other projects' holders are never named). Text is plain; the page never links it anywhere but the card.</summary>
public sealed record ResourceWaitDto(string Resource, string Display, int Held, int Capacity, bool External, string? ExternalReason,
    string? ExternalDetail, IReadOnlyList<ResourceHolderDto> HeldBy, int OtherHolders);

public sealed record ResourceHolderDto(string CardId, string Title);

/// <summary><c>Choice</c>: wait | substitute | try_now. <c>Episode</c>: the <c>wait.episode</c> the owner was looking at.</summary>
public sealed record QuotaDecisionBody(string Choice, string Episode);

public static partial class BoardApi
{
    public const string QuotaChangedMessage = "The quota state changed since you opened this card. Its current state is shown now.";

    /// <summary>The quota wait of one state for one card under one quota spec, or null (not held, nothing chosen).</summary>
    private static WaitDto? QuotaWaitOf(QuotaStateSpec spec, QuotaSnapshot snapshot, QuotaDecisionView? decision, DateTime enteredUtc)
    {
        var verdict = QuotaGate.Evaluate(spec, snapshot, decision, enteredUtc);
        if (verdict.Hold is { } hold) return ToDto(hold);
        if (verdict.OwnerSubstitute.FirstOrDefault() is { } chosen && snapshot.ByFamily.TryGetValue(chosen, out var s))
        {
            // The owner chose the alternative and no worker has picked the card up yet: say so, and let them change their mind.
            var fallbacks = spec.Roles.Where(r => !r.Chain && r.Families.Count == 1 && r.Families[0] == chosen).SelectMany(r => r.FallbackFamilies).ToList();
            var alternative = fallbacks.FirstOrDefault(f => f is not null && f != chosen && !snapshot.Blocked(f))
                ?? (fallbacks.Any(f => f is null) ? "local" : null);
            return ToDto(new QuotaHold(chosen, s.Status, s.ResetsAtUtc, s.NextProbeUtc, s.LimitType, s.OutSinceUtc,
                QuotaPolicy.Ask, NeedsOwner: false, CanSubstitute: true, SubstituteFamily: alternative, Decided: "substitute"));
        }
        return null;
    }

    /// <summary>
    /// The waits among <paramref name="cards"/>, by card id (P4-2, P4-3). A card gets one only when it sits in a column that maps to
    /// one actionable state (M7). Each live worker is judged ALONE against the whole effective state (what quota makes it need: the
    /// fallback's provider where a role is moved, and only the fallbacks THAT worker can run), never by mixing "a worker that can
    /// run the primary" with "another that can run the fallback". The card waits for a worker when none can run it; a capability
    /// wait comes before a quota wait (A6). No live worker means no capability wait (A7) and a quota wait from the plain spec; a
    /// live worker with unknown capabilities (an older build) counts as able.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, WaitDto>> WaitsAsync(
        TaskBoard.Board.Claims.PgWorkers workers, IOptions<WorkersOptions> workerOptions, TaskBoard.Board.Resources.PgResourceReader? resources,
        PgHarnessQuota store, PgQuotaDecisions decisions, QuotaAccounts accounts, WorkflowColumns wf, string project,
        IEnumerable<BoardCard> cards, CancellationToken ct, bool capability = true)
    {
        var result = new Dictionary<string, WaitDto>(StringComparer.Ordinal);
        var liveWorkers = await workers.LiveWorkersAsync(project, workerOptions.Value.LostAfterSeconds, ct);
        var live = liveWorkers.Select(w => w.Caps).ToList();

        // Primaries decide the hold; fallback families are loaded too so a fallback whose account is out is never offered or used.
        var families = wf.States.Where(s => s.Quota is not null).SelectMany(s => s.Quota!.Roles)
            .SelectMany(r => r.Families.Concat(r.FallbackFamilies.Where(f => f is not null).Select(f => f!)))
            .Distinct(StringComparer.Ordinal).ToList();
        var snapshot = families.Count == 0 ? QuotaSnapshot.Empty : await store.LoadAsync(families, accounts, ct);
        var latest = snapshot.IsEmpty ? new Dictionary<string, QuotaDecisionView>() : await decisions.LoadLatestAsync(project, null, ct);

        // The slots, read once (P4-4); only when a worker is running and some state calls an executor.
        ResourceContext? resourceCtx = null;
        if (resources is not null && live.Count > 0 && wf.States.Any(s => s.FirstCall is { Count: > 0 }))
        {
            var rsnap = await resources.LoadAsync(project, ct);
            if (!rsnap.IsEmpty)
                resourceCtx = new ResourceContext(rsnap);
        }

        foreach (var card in cards)
        {
            if (card.Working is not null) continue;
            var states = wf.States.Where(s => string.Equals(s.Column, card.ColumnId, StringComparison.Ordinal)
                && s.GateType is "agent_run" or "step_loop" or "system_merge").ToList();
            if (states.Count != 1) continue;
            var state = states[0];
            var entered = (card.ColumnEnteredAt ?? DateTimeOffset.MinValue).UtcDateTime;
            var decision = latest.GetValueOrDefault(card.Id);
            var quotaApplies = state.GateType is "agent_run" or "step_loop" && state.Quota is not null && !snapshot.IsEmpty;

            if (live.Count == 0)
            {
                if (quotaApplies && QuotaWaitOf(state.Quota!, snapshot, decision, entered) is { } plain) result[card.Id] = plain;
                continue;
            }

            // Judge every live worker alone.
            var judged = new List<(string Host, WorkerCapabilities Caps, IReadOnlyList<Requirement> Missing, WaitDto? Quota, bool CanSubstitute)>();
            foreach (var (host, w) in liveWorkers)
            {
                IReadOnlyList<Requirement> needs = state.Needs ?? [];
                QuotaStateSpec? spec = state.Quota;
                if (state.NeedSpec is { } needSpec)
                {
                    var view = EffectiveNeeds.For(needSpec, w, quotaApplies ? state.QuotaFor : null, snapshot, decision, entered);
                    needs = view.Needs;
                    spec = view.Quota ?? spec;
                }
                var missing = w.IsUnknown ? [] : CapabilityMatch.Missing(needs, w);
                var quota = quotaApplies && spec is not null ? QuotaWaitOf(spec, snapshot, decision, entered) : null;
                // Could THIS worker carry out the substitution (every swapped role on its fallback, plus everything else the state
                // needs)? Never a mix of one worker's primary with another's fallback.
                var canSubstitute = quota is { CanSubstitute: true }
                    && (w.IsUnknown || SubstituteNeeds(state, w, snapshot, entered) is { } sub && CapabilityMatch.Missing(sub, w).Count == 0);
                judged.Add((host, w, missing, quota, canSubstitute));
            }

            // Some worker can run it now: no capability or quota wait (a chosen substitution still shows, as before). Last in order
            // comes a resource wait (P4-4): the slot its first call needs, on the provider quota would swap in, is full.
            if (judged.Any(j => j.Missing.Count == 0 && j.Quota is null))
            {
                if (resourceCtx is not null && ResourceWaitFor(resourceCtx, state, card, snapshot, decision, entered, accounts, judged.Where(j => j.Missing.Count == 0 && j.Quota is null).Select(j => (j.Host, TakesLeases(j.Caps))).ToList()) is { } byResource)
                    result[card.Id] = byResource;
                continue;
            }

            // Held by quota: the workers that could run it (or run it substituted). Prefer the view that offers the alternative, and
            // offer it only when some single worker can carry it out.
            var held = judged.Where(j => j.Quota is not null && (j.Missing.Count == 0 || j.CanSubstitute)).ToList();
            if (held.Count > 0)
            {
                var canSub = held.Any(j => j.CanSubstitute);
                var pick = (held.FirstOrDefault(j => j.CanSubstitute) is { Quota: not null } p ? p : held[0]).Quota!;
                result[card.Id] = canSub ? pick : pick with { CanSubstitute = false, NeedsOwner = false, SubstituteProvider = null };
                continue;
            }

            if (capability)
            {
                var smallest = CapabilityMatch.WaitFor(w => NeedsOf(state, w, quotaApplies, snapshot, decision, entered), live);
                if (smallest is not null)
                {
                    result[card.Id] = new WaitDto("capability", "", "", null, null, null, QuotaPolicy.Wait, NeedsOwner: false,
                        CanSubstitute: false, SubstituteProvider: null, Decided: null, Episode: "",
                        Missing: smallest.Select(m => m.ToString()).ToList(), Workers: live.Count);
                }
            }

            if (!result.ContainsKey(card.Id) && resourceCtx is not null
                && ResourceWaitFor(resourceCtx, state, card, snapshot, decision, entered, accounts, judged.Where(j => j.Missing.Count == 0).Select(j => (j.Host, TakesLeases(j.Caps))).ToList()) is { } byResource2)
                result[card.Id] = byResource2;
        }
        return result;
    }

    private sealed record ResourceContext(TaskBoard.Board.Resources.ResourceSnapshot Snapshot);

    /// <summary>Whether a worker advertises that it takes resource leases (P4-4). Unknown capabilities (an older build) do not.</summary>
    private static bool TakesLeases(WorkerCapabilities caps) => caps.FlagList.Contains(TaskBoard.Board.Resources.ResourceMapping.LeasesFlag);

    /// <summary>
    /// The resource wait of one card (P4-4), by the rule the worker's gate uses: only the first executor call of the card's state
    /// counts, on the provider quota would put there (the fallback of a role that is swapped this pickup), and the card waits only
    /// when it could not start on ANY host of a worker that can run it (it passed the capability and quota checks for this card), and only when every such worker takes leases. Holders are named only within this project.
    /// </summary>
    private static WaitDto? ResourceWaitFor(ResourceContext ctx, WorkflowStateInfo state, BoardCard card, QuotaSnapshot quota,
        QuotaDecisionView? decision, DateTime entered, QuotaAccounts accounts, IReadOnlyList<(string Host, bool Leases)> candidates)
    {
        if (state.GateType is not ("agent_run" or "step_loop") || state.FirstCall is not { Count: > 0 } first) return null;
        if (state.FirstRole is { } role && state.Quota is not null && !quota.IsEmpty
            && QuotaGate.Swaps(state.Quota, quota, decision, entered).TryGetValue(role, out var swap))
            first = [swap.FallbackProvider]; // the role runs on its fallback this pickup: that provider's slot is the one that matters

        TaskBoard.Board.Resources.ResourceBlock? shown = null;
        string? shownHost = null;
        // A worker that takes no leases (the stub, an older build) starts the card whatever the slots hold: then nothing is waiting.
        if (candidates.Any(c => !c.Leases)) return null;
        foreach (var host in candidates.Count == 0 ? [""] : candidates.Select(c => c.Host).Distinct().ToList())
        {
            var block = TaskBoard.Board.Resources.ResourceWait.Evaluate(first, p => TaskBoard.Board.Resources.ResourceMapping.For(p, accounts), ctx.Snapshot.UsageFor(host));
            if (block is null) return null; // some worker could start it
            shown ??= block;
            shownHost ??= host;
        }
        if (shown is null) return null;

        var holders = ctx.Snapshot.Holders(shown.Resource, shownHost ?? "");
        var named = holders.Where(h => h.CardTitle is not null).Take(3)
            .Select(h => new ResourceHolderDto(h.CardId.ToString(System.Globalization.CultureInfo.InvariantCulture), Plain(h.CardTitle!, keepLines: false)))
            .ToList();
        var info = new ResourceWaitDto(shown.Resource, TaskBoard.Board.Resources.ResourceMapping.Display(shown.Resource, accounts), shown.Held, shown.Capacity,
            shown.External, shown.ExternalReason is null ? null : Plain(shown.ExternalReason, keepLines: false),
            shown.ExternalDetail is null ? null : Plain(shown.ExternalDetail, keepLines: false), named, Math.Max(0, holders.Count - named.Count));
        return new WaitDto("resource", "", "", null, null, null, QuotaPolicy.Wait, NeedsOwner: false, CanSubstitute: false,
            SubstituteProvider: null, Decided: null, Episode: "", Resource: info);
    }

    /// <summary>
    /// What the state needs from this worker if the owner chose the alternative for every blocked family (the roles moved to the
    /// fallbacks THIS worker can run), or null when nothing would move. Pure: nothing is written.
    /// </summary>
    private static IReadOnlyList<Requirement>? SubstituteNeeds(WorkflowStateInfo state, WorkerCapabilities w, QuotaSnapshot snapshot, DateTime entered)
    {
        if (state.NeedSpec is not { } needSpec || state.QuotaFor is not { } quotaFor) return null;
        var spec = quotaFor((provider, requires) => EffectiveNeeds.CanRunFallback(w, provider, requires));
        var swaps = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (family, st) in snapshot.ByFamily)
        {
            if (!snapshot.Blocked(family) || st.OutSinceUtc is not { } since) continue;
            var chosen = new QuotaDecisionView(0, "substitute", since, spec.StateName, entered, family);
            foreach (var (role, swap) in QuotaGate.Swaps(spec, snapshot, chosen, entered)) swaps[role] = swap.FallbackProvider;
        }
        return swaps.Count == 0 ? null : needSpec.Compose(swaps);
    }

    private static IReadOnlyList<Requirement> NeedsOf(WorkflowStateInfo state, WorkerCapabilities w, bool quotaApplies,
        QuotaSnapshot snapshot, QuotaDecisionView? decision, DateTime entered) =>
        state.NeedSpec is { } spec
            ? EffectiveNeeds.For(spec, w, quotaApplies ? state.QuotaFor : null, snapshot, decision, entered).Needs
            : state.Needs ?? [];

    internal static WaitDto ToDto(QuotaHold h) => new(
        "quota", h.Family, QuotaFamily.Display(h.Family),
        Utc(h.ResetsAtUtc), Utc(h.ResetsAtUtc ?? h.NextProbeUtc), h.LimitType, h.Policy, h.NeedsOwner, h.CanSubstitute,
        h.SubstituteFamily is null ? null : h.SubstituteFamily == "local" ? "the local model" : QuotaFamily.Display(h.SubstituteFamily),
        h.Decided, (h.OutSinceUtc ?? default).ToString("O"));

    private static DateTimeOffset? Utc(DateTime? d) => d is { } v ? new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)) : null;

    private static void MapQuota(RouteGroupBuilder cards)
    {
        cards.MapPost("/{id}/quota-decision", async (string project, string id, QuotaDecisionBody req, NpgsqlDataSource db,
            WorkflowColumns wf, PgHarnessQuota store, PgQuotaDecisions decisions, QuotaAccounts accounts,
            ClaimsPrincipal user, TaskBoard.Board.Claims.PgWorkers workers, IOptions<WorkersOptions> workerOptions, CancellationToken ct) =>
        {
            if (await RequireProjectAsync(db, project, ct) is { } bad) return bad;
            if (req is null || req.Choice is not ("wait" or "substitute" or "try_now"))
                return Results.BadRequest(new { error = "Choice must be wait, substitute or try_now." });
            if (!long.TryParse(id, out var cardId)) return Results.NotFound();

            await using var conn = await db.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            // Card row first: the lock order of every decision path.
            string column;
            DateTime entered;
            bool working;
            await using (var lockCmd = new NpgsqlCommand(
                $"SELECT title, column_name, column_entered_utc, ({TaskBoard.Board.CardWorkingRule.Working}) FROM board_card WHERE card_id = $1 AND project_id = $2 FOR UPDATE", conn, tx))
            {
                lockCmd.Parameters.AddWithValue(cardId);
                lockCmd.Parameters.AddWithValue(project);
                await using var r = await lockCmd.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) return Results.NotFound();
                column = r.GetString(1);
                entered = DateTime.SpecifyKind(r.GetDateTime(2), DateTimeKind.Utc);
                working = r.GetBoolean(3);
            }
            if (working) return Results.Conflict(new { error = WorkingMessage });

            var card = new BoardCard(id, "", "", column, ColumnEnteredAt: new DateTimeOffset(entered));
            var waits = await WaitsAsync(workers, workerOptions, null, store, decisions, accounts, wf, project, [card], ct, capability: false);
            if (!waits.TryGetValue(id, out var wait) || wait.Reason != "quota"
                || !DateTime.TryParse(req.Episode, null, System.Globalization.DateTimeStyles.RoundtripKind, out var episode)
                || Math.Abs((episode.ToUniversalTime() - EpisodeOf(wait)).Ticks) >= 10)
                return Results.Conflict(new { error = QuotaChangedMessage });

            var stateName = wf.States.Single(s => string.Equals(s.Column, column, StringComparison.Ordinal)
                && s.GateType is "agent_run" or "step_loop").Name;
            var by = user.Identity?.Name ?? "owner";
            string what;
            switch (req.Choice)
            {
                case "wait":
                    await decisions.AddAsync(project, cardId, stateName, entered, wait.Family, episode.ToUniversalTime(), "wait", by, conn, tx, ct);
                    what = $"Chose to wait for {wait.Provider} quota.";
                    break;
                case "substitute":
                    if (!wait.CanSubstitute) return Results.BadRequest(new { error = "There is no alternative to use for this card." });
                    await decisions.AddAsync(project, cardId, stateName, entered, wait.Family, episode.ToUniversalTime(), "substitute", by, conn, tx, ct);
                    what = $"Chose to run this card once on {wait.SubstituteProvider} instead of {wait.Provider}, whose quota is out.";
                    break;
                default:
                    // Account-wide from a project-scoped endpoint: one login serves every project, and the board has one owner (D19).
                    if (!await store.TryNowAsync(wait.Family, accounts.For(wait.Family), ct))
                        return Results.Conflict(new { error = QuotaChangedMessage });
                    what = $"Asked to try {wait.Provider} again now.";
                    break;
            }
            await tx.CommitAsync(ct);

            try
            {
                // In the history, not as a comment: a comment would change the rerun hash of every cached step.
                await new TaskBoard.Board.Events.PgCardEvents(db, Opts(project, user)).AddAsync(
                    new TaskBoard.Board.Events.CardEvent(id, TaskBoard.Board.Events.CardEventKind.Run, what,
                        State: stateName, Outcome: "quota_decision",
                        Data: new Dictionary<string, string> { ["choice"] = req.Choice, ["family"] = wait.Family, ["by_owner"] = "true" }), ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The decision stands; only its history line is missing.
            }
            return Results.NoContent();
        });
    }

    private static DateTime EpisodeOf(WaitDto wait) =>
        DateTime.Parse(wait.Episode, null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
}

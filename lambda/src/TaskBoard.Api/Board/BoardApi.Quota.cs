using System.Security.Claims;
using Microsoft.Extensions.Options;
using Npgsql;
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

    /// <summary>The quota waits among <paramref name="cards"/>, by card id. A card gets one only when it sits in a column that maps to one actionable state (M7).</summary>
    internal static async Task<IReadOnlyDictionary<string, WaitDto>> QuotaWaitsAsync(
        PgHarnessQuota store, PgQuotaDecisions decisions, QuotaAccounts accounts, WorkflowColumns wf, string project,
        IEnumerable<BoardCard> cards, CancellationToken ct, IReadOnlyList<TaskBoard.Board.Capabilities.WorkerCapabilities>? liveWorkers = null)
    {
        var result = new Dictionary<string, WaitDto>(StringComparer.Ordinal);
        var families = wf.States.Where(s => s.Quota is not null).SelectMany(s => s.Quota!.Roles).SelectMany(r => r.Families)
            .Distinct(StringComparer.Ordinal).ToList();
        if (families.Count == 0) return result;
        var snapshot = await store.LoadAsync(families, accounts, ct);
        if (snapshot.IsEmpty) return result;
        var latest = await decisions.LoadLatestAsync(project, null, ct);

        foreach (var card in cards)
        {
            if (card.Working is not null) continue;
            var states = wf.States.Where(s => string.Equals(s.Column, card.ColumnId, StringComparison.Ordinal)
                && s.GateType is "agent_run" or "step_loop").ToList();
            if (states.Count != 1 || states[0].Quota is not { } spec) continue;
            // H3: a fallback no live worker can run is no way out. No live worker, or an old one with unknown capabilities, counts as able.
            if (liveWorkers is { Count: > 0 } && states[0].QuotaFor is { } quotaFor)
                spec = quotaFor((provider, requires) => CanAnyRun(liveWorkers, provider, requires));
            var verdict = QuotaGate.Evaluate(spec, snapshot, latest.GetValueOrDefault(card.Id),
                (card.ColumnEnteredAt ?? DateTimeOffset.MinValue).UtcDateTime);
            if (verdict.Hold is { } hold) result[card.Id] = ToDto(hold);
            else if (verdict.OwnerSubstitute.FirstOrDefault() is { } chosen && snapshot.ByFamily.TryGetValue(chosen, out var s))
            {
                // The owner chose the alternative and no worker has picked the card up yet: say so, and let them change their mind.
                var fallbacks = spec.Roles.Where(r => !r.Chain && r.Families.Count == 1 && r.Families[0] == chosen).SelectMany(r => r.FallbackFamilies).ToList();
                var alternative = fallbacks.FirstOrDefault(f => f is not null && f != chosen && !snapshot.Blocked(f))
                    ?? (fallbacks.Any(f => f is null) ? "local" : null);
                result[card.Id] = ToDto(new QuotaHold(chosen, s.Status, s.ResetsAtUtc, s.NextProbeUtc, s.LimitType, s.OutSinceUtc,
                    QuotaPolicy.Ask, NeedsOwner: false, CanSubstitute: true, SubstituteFamily: alternative, Decided: "substitute"));
            }
        }
        return result;
    }

    private static bool CanAnyRun(IReadOnlyList<TaskBoard.Board.Capabilities.WorkerCapabilities> live, string? provider, IReadOnlyList<string> requires)
    {
        var needs = TaskBoard.Board.Capabilities.Requirements.Compose([provider], [requires], stepLoop: false);
        return live.Any(w => w.IsUnknown || TaskBoard.Board.Capabilities.CapabilityMatch.Missing(needs, w).Count == 0);
    }

    /// <summary>
    /// The waits among <paramref name="cards"/>: a capability wait (no live worker can run the card, P4-2) first, else a quota wait
    /// (A6). With no live worker there is no capability wait (A7); a live worker with unknown capabilities (an old build) counts as able.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<string, WaitDto>> WaitsAsync(
        TaskBoard.Board.Claims.PgWorkers workers, IOptions<WorkersOptions> workerOptions, TaskBoard.Board.Resources.PgResourceReader resources,
        PgHarnessQuota store, PgQuotaDecisions decisions, QuotaAccounts accounts, WorkflowColumns wf, string project,
        IEnumerable<BoardCard> cards, CancellationToken ct)
    {
        var list = cards.ToList();
        var live = await workers.LiveCapabilitiesAsync(project, workerOptions.Value.LostAfterSeconds, ct);
        var quota = await QuotaWaitsAsync(store, decisions, accounts, wf, project, list, ct, live);
        if (live.Count == 0) return quota;

        var result = CapabilityWaits(wf, list, quota, live);

        // Last in order (capability, then quota, then resource): a card that has no other wait and whose first call needs a full slot.
        var withResource = list.Where(c => !result.ContainsKey(c.Id) && c.Working is null).ToList();
        if (withResource.Count > 0 && wf.States.Any(s => s.FirstCall is { Count: > 0 }))
        {
            var snapshot = await resources.LoadAsync(project, ct);
            if (!snapshot.IsEmpty)
            {
                var hosts = await workers.LiveHostsAsync(project, workerOptions.Value.LostAfterSeconds, ct);
                foreach (var card in withResource)
                    if (ResourceWaitFor(wf, card, snapshot, hosts, accounts) is { } dto) result[card.Id] = dto;
            }
        }
        return result;
    }

    /// <summary>
    /// The resource wait of one card (P4-4), by the rule the worker's gate uses: only the first executor call of the card's state
    /// counts, and the card waits only when it could not start on ANY running worker's host. Holders are named only within this project.
    /// </summary>
    internal static WaitDto? ResourceWaitFor(WorkflowColumns wf, BoardCard card, TaskBoard.Board.Resources.ResourceSnapshot snapshot,
        IReadOnlyList<string> hosts, QuotaAccounts accounts)
    {
        var states = wf.States.Where(s => string.Equals(s.Column, card.ColumnId, StringComparison.Ordinal)
            && s.GateType is "agent_run" or "step_loop").ToList();
        if (states.Count != 1 || states[0].FirstCall is not { Count: > 0 } first) return null;

        TaskBoard.Board.Resources.ResourceBlock? shown = null;
        string? shownHost = null;
        foreach (var host in hosts.Count == 0 ? [""] : hosts)
        {
            var block = TaskBoard.Board.Resources.ResourceWait.Evaluate(first, p => TaskBoard.Board.Resources.ResourceMapping.For(p, accounts), snapshot.UsageFor(host));
            if (block is null) return null; // some worker could start it
            shown ??= block;
            shownHost ??= host;
        }
        if (shown is null) return null;

        var holders = snapshot.Holders(shown.Resource, shownHost ?? "");
        var named = holders.Where(h => h.CardTitle is not null).Take(3)
            .Select(h => new ResourceHolderDto(h.CardId.ToString(System.Globalization.CultureInfo.InvariantCulture), Plain(h.CardTitle!, keepLines: false)))
            .ToList();
        var info = new ResourceWaitDto(shown.Resource, TaskBoard.Board.Resources.ResourceMapping.Display(shown.Resource, accounts), shown.Held, shown.Capacity,
            shown.External, shown.ExternalReason is null ? null : Plain(shown.ExternalReason, keepLines: false),
            shown.ExternalDetail is null ? null : Plain(shown.ExternalDetail, keepLines: false), named, Math.Max(0, holders.Count - named.Count));
        return new WaitDto("resource", "", "", null, null, null, QuotaPolicy.Wait, NeedsOwner: false, CanSubstitute: false,
            SubstituteProvider: null, Decided: null, Episode: "", Resource: info);
    }

    private static Dictionary<string, WaitDto> CapabilityWaits(
        WorkflowColumns wf, List<BoardCard> list, IReadOnlyDictionary<string, WaitDto> quota,
        IReadOnlyList<TaskBoard.Board.Capabilities.WorkerCapabilities> live)
    {
        var result = new Dictionary<string, WaitDto>(quota, StringComparer.Ordinal);
        foreach (var card in list)
        {
            if (card.Working is not null) continue;
            var states = wf.States.Where(s => string.Equals(s.Column, card.ColumnId, StringComparison.Ordinal)
                && s.GateType is "agent_run" or "step_loop" or "system_merge").ToList();
            if (states.Count != 1 || states[0].Needs is not { Count: > 0 } needs) continue;
            if (TaskBoard.Board.Capabilities.CapabilityMatch.WaitFor(needs, live) is not { } missing) continue;
            result[card.Id] = new WaitDto("capability", "", "", null, null, null, QuotaPolicy.Wait, NeedsOwner: false,
                CanSubstitute: false, SubstituteProvider: null, Decided: null, Episode: "", Missing: missing.Select(m => m.ToString()).ToList(),
                Workers: live.Count);
        }
        return result;
    }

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
            var live = await workers.LiveCapabilitiesAsync(project, workerOptions.Value.LostAfterSeconds, ct);
            var waits = await QuotaWaitsAsync(store, decisions, accounts, wf, project, [card], ct, live);
            if (!waits.TryGetValue(id, out var wait)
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

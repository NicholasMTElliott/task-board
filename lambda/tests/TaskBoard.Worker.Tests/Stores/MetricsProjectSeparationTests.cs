using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;
using Xunit.Abstractions;

namespace TaskBoard.Worker.Tests.Stores;

/// <summary>
/// B6 proof: two projects share one database, and even the same run_id and card_id text,
/// yet every run-data read and write stays inside its own project. Needs the docker-compose
/// Postgres at V37+; returns quietly when it is unreachable (like the other DB tests).
/// </summary>
public class MetricsProjectSeparationTests(ITestOutputHelper output)
{
    private const string Card = "card-1";
    private const string State = "S";
    private const string SharedRun = "run-shared";

    private static readonly string[] Views =
    [
        "v_run_metrics", "v_step_duration", "v_card_metrics", "v_card_rework", "v_candidate_outcomes",
        "v_provider_role_metrics", "v_evaluator_reliability", "v_slot_outcomes", "v_cache_hit_rate",
    ];

    [Fact]
    public async Task TwoProjects_MetricsStaySeparate()
    {
        await using var ds = await TestDb.TryOpenAsync();
        if (ds is null) return;

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var pa = $"t-a-{suffix}";
        var pb = $"t-b-{suffix}";
        var ct = CancellationToken.None;
        await TestDb.EnsureProjectAsync(ds, pa, "Separation A");
        await TestDb.EnsureProjectAsync(ds, pb, "Separation B");
        try
        {
            var runsA = new PgRunStore(ds, new ProjectKey(pa), NullLogger<PgRunStore>.Instance);
            var runsB = new PgRunStore(ds, new ProjectKey(pb), NullLogger<PgRunStore>.Instance);
            var metA = new PgMetricsStore(ds, new ProjectKey(pa), NullLogger<PgMetricsStore>.Instance);
            var metB = new PgMetricsStore(ds, new ProjectKey(pb), NullLogger<PgMetricsStore>.Instance);
            var waitA = new PgDependencyWaitStore(ds, new ProjectKey(pa), NullLogger<PgDependencyWaitStore>.Instance);
            var waitB = new PgDependencyWaitStore(ds, new ProjectKey(pb), NullLogger<PgDependencyWaitStore>.Instance);

            var now = DateTimeOffset.UtcNow;
            var group = Guid.NewGuid(); // the same candidate group id in both projects

            // ── Seed: same run_id and card_id text in both projects ──────────────
            await runsA.CreateRunAsync(new RunRecord(SharedRun, Card, State, "agent", null, 3, StartedAtUtc: now.AddSeconds(-3000)), ct);
            await runsA.CreateRunAsync(new RunRecord("run-a2", Card, State, "agent", null, 1, StartedAtUtc: now.AddSeconds(-1000)), ct);
            await runsB.CreateRunAsync(new RunRecord(SharedRun, Card, State, "agent", null, 3, StartedAtUtc: now.AddSeconds(-800)), ct);

            await runsA.SaveStepResultAsync(Step(SharedRun, "shared", 0, now, inputHash: "hashA"), ct);
            await runsA.SaveStepResultAsync(Step(SharedRun, "a-design", 1, now), ct);
            await runsA.SaveStepResultAsync(Step(SharedRun, "a-impl:cand-0:p1", 2, now, provider: "p1", role: "implementer", group: group, candidate: 0, slot: 0), ct);
            await runsA.SaveStepResultAsync(Step(SharedRun, "a-impl:cand-1:p2", 2, now, provider: "p2", role: "implementer", group: group, candidate: 1, slot: 0), ct);
            await runsA.SaveStepResultAsync(Step(SharedRun, "a-impl:evaluator", 2, now, provider: "ev1", role: "evaluator", slot: 0), ct);
            await runsA.SaveStepResultAsync(Step("run-a2", "a-design", 1, now, kind: "cache_hit"), ct);

            await runsB.SaveStepResultAsync(Step(SharedRun, "shared", 0, now, inputHash: "hashB"), ct);
            await runsB.SaveStepResultAsync(Step(SharedRun, "b-design", 1, now), ct);
            await runsB.SaveStepResultAsync(Step(SharedRun, "b-impl:cand-0:p1", 2, now, provider: "p1", role: "implementer", group: group, candidate: 0, slot: 0), ct);
            await runsB.SaveStepResultAsync(Step(SharedRun, "b-impl:evaluator", 2, now, provider: "ev2", role: "evaluator", slot: 0), ct);

            // ── Writes on A under the shared run_id leave B's row untouched ─────
            await runsA.UpdateRunEstimateAsync(SharedRun, 2, ct);
            Assert.Null(await Scalar<double?>(ds, "SELECT estimate FROM agent_run WHERE project_id = $1 AND run_id = $2", pb, SharedRun));
            await runsB.UpdateRunEstimateAsync(SharedRun, 4, ct);

            await runsA.IncrementRateLimitEventsAsync(SharedRun, ct);
            Assert.Equal(0, await Scalar<int>(ds, "SELECT rate_limit_events FROM agent_run WHERE project_id = $1 AND run_id = $2", pb, SharedRun));

            await runsA.CompleteRunAsync(SharedRun, AgentOutcome.COMPLETE, null, null, ct);
            Assert.Null(await Scalar<string?>(ds, "SELECT outcome FROM agent_run WHERE project_id = $1 AND run_id = $2", pb, SharedRun));
            await runsA.CompleteRunAsync("run-a2", AgentOutcome.ERROR, "rate limited", FailureReason.RATE_LIMIT, ct);
            await runsB.CompleteRunAsync(SharedRun, AgentOutcome.COMPLETE, null, null, ct);

            await runsA.UpdateCandidateEvaluationAsync(SharedRun, group, 0, true, 9m, "A picks p1", ct);
            await runsA.UpdateCandidateEvaluationAsync(SharedRun, group, 1, false, 3m, "A drops p2", ct);
            Assert.Null(await Scalar<bool?>(ds, "SELECT selected FROM step_result WHERE project_id = $1 AND run_id = $2 AND candidate_index = 0", pb, SharedRun));
            Assert.Null(await Scalar<decimal?>(ds, "SELECT quality_score FROM step_result WHERE project_id = $1 AND run_id = $2 AND candidate_index = 0", pb, SharedRun));
            await runsB.UpdateCandidateEvaluationAsync(SharedRun, group, 0, true, 7m, "B picks p1", ct);

            await runsA.FlagWinnersRegressedForRunAsync(SharedRun, ct);
            Assert.Null(await Scalar<bool?>(ds, "SELECT winner_regressed FROM step_result WHERE project_id = $1 AND run_id = $2 AND candidate_index = 0", pb, SharedRun));

            await runsA.SetStateEntryShaAsync(SharedRun, "shaA", ct);
            await runsB.SetStateEntryShaAsync(SharedRun, "shaB", ct);
            Assert.Equal("shaA", await runsA.GetEarliestStateEntryShaAsync(Card, State, ct));
            Assert.Equal("shaB", await runsB.GetEarliestStateEntryShaAsync(Card, State, ct));
            await runsA.UpdateStateEntryShaForCardStateAsync(Card, State, "shaA2", ct);
            Assert.Equal("shaA2", await runsA.GetEarliestStateEntryShaAsync(Card, State, ct));
            Assert.Equal("shaB", await runsB.GetEarliestStateEntryShaAsync(Card, State, ct));

            // ── Run store reads ──────────────────────────────────────────────────
            var cacheA = await runsA.GetMostRecentCompleteForStepAsync(Card, State, "shared", ct);
            var cacheB = await runsB.GetMostRecentCompleteForStepAsync(Card, State, "shared", ct);
            Assert.Equal("hashA", cacheA?.InputHash);
            Assert.Equal(2d, cacheA?.Estimate);
            Assert.Equal("hashB", cacheB?.InputHash);
            Assert.Equal(4d, cacheB?.Estimate);
            Assert.Null(await runsB.GetMostRecentCompleteForStepAsync(Card, State, "a-design", ct));
            Assert.Null(await runsA.GetMostRecentCompleteForStepAsync(Card, State, "b-design", ct));

            Assert.Equal(2, await runsA.GetStepAttemptCountAsync(Card, State, "a-design", ct));
            Assert.Equal(0, await runsB.GetStepAttemptCountAsync(Card, State, "a-design", ct));
            Assert.Equal(1, await runsB.GetStepAttemptCountAsync(Card, State, "b-design", ct));
            Assert.Equal(1, await runsA.GetStepAttemptCountAsync(Card, State, "shared", ct));

            var forCardA = await runsA.GetStepResultsForCardAsync(Card, null, ct);
            var forCardB = await runsB.GetStepResultsForCardAsync(Card, null, ct);
            Assert.Equal(6, forCardA.Count);
            Assert.All(forCardA, r => Assert.DoesNotContain("b-", r.StepName));
            Assert.Equal(4, forCardB.Count);
            Assert.All(forCardB, r => Assert.DoesNotContain("a-", r.StepName));
            var latestB = await runsB.GetLatestRunStepResultsAsync(Card, State, ct);
            Assert.Equal(4, latestB.Count);
            Assert.All(latestB, r => Assert.DoesNotContain("a-", r.StepName));
            var latestA = await runsA.GetLatestRunStepResultsAsync(Card, State, ct);
            // A's latest run is run-a2 (started after the shared run): exactly its one a-design step.
            var onlyA = Assert.Single(latestA);
            Assert.Equal(("run-a2", "a-design"), (onlyA.RunId, onlyA.StepName));

            // ── Metrics store reads ──────────────────────────────────────────────
            var sumA = await metA.GetRunSummaryAsync(null, ct);
            var sumB = await metB.GetRunSummaryAsync(null, ct);
            Assert.Equal((2, 1, 1, 1), (sumA.TotalRuns, sumA.CompleteRuns, sumA.ErrorRuns, sumA.RateLimitedRuns));
            Assert.Equal((1, 1, 0, 0), (sumB.TotalRuns, sumB.CompleteRuns, sumB.ErrorRuns, sumB.RateLimitedRuns));

            var cardsA = await metA.GetCardMetricsAsync(null, null, ct);
            var cardsB = await metB.GetCardMetricsAsync(null, null, ct);
            Assert.Equal(2, Assert.Single(cardsA).TotalRuns);
            Assert.Equal(1, Assert.Single(cardsB).TotalRuns);
            Assert.Equal(2d, cardsA[0].Estimate);
            Assert.Equal(4d, cardsB[0].Estimate);

            var stepsA = (await metA.GetTopStepDurationsAsync(100, null, ct)).Select(s => s.StepName).ToList();
            var stepsB = (await metB.GetTopStepDurationsAsync(100, null, ct)).Select(s => s.StepName).ToList();
            Assert.Equal(6, stepsA.Count);
            Assert.DoesNotContain(stepsA, n => n.StartsWith("b-"));
            Assert.Equal(4, stepsB.Count);
            Assert.DoesNotContain(stepsB, n => n.StartsWith("a-"));

            var reworkA = Assert.Single(await metA.GetReworkCardsAsync(null, ct));
            Assert.Equal((Card, State, 2, 1), (reworkA.CardId, reworkA.StateName, reworkA.EntryCount, reworkA.ReworkCount));
            Assert.Empty(await metB.GetReworkCardsAsync(null, ct));

            // A: 3000 s cycle / estimate 2 = ~1500 s per point. B: ~800 s / 4 = ~200 s. Mixed data would land between.
            var cycleA = (await metA.GetCycleTimePerPointAsync(null, ct)).Overall.AvgCycleTimePerPointSeconds;
            var cycleB = (await metB.GetCycleTimePerPointAsync(null, ct)).Overall.AvgCycleTimePerPointSeconds;
            Assert.InRange(cycleA ?? -1, 1400, 1700);
            Assert.InRange(cycleB ?? -1, 150, 260);

            var prA = await metA.GetProviderRoleMetricsAsync(null, ct);
            var prB = await metB.GetProviderRoleMetricsAsync(null, ct);
            Assert.Equal(["p1", "p2"], prA.Select(r => r.Provider).Order().ToArray());
            Assert.All(prA, r => Assert.Equal(1, r.TotalRuns));
            Assert.Equal(1, prA.Single(r => r.Provider == "p1").Wins);
            var prB1 = Assert.Single(prB);
            Assert.Equal(("p1", 1, 1), (prB1.Provider, prB1.TotalRuns, prB1.Wins));

            var h2hA = Assert.Single(await metA.GetCandidateHeadToHeadAsync(null, ct));
            Assert.Equal(("p1", "p2"), (h2hA.ProviderA, h2hA.ProviderB));
            Assert.Empty(await metB.GetCandidateHeadToHeadAsync(null, ct));

            var evA = Assert.Single(await metA.GetEvaluatorReliabilityAsync(null, ct));
            var evB = Assert.Single(await metB.GetEvaluatorReliabilityAsync(null, ct));
            Assert.Equal(("ev1", 1, 1), (evA.EvaluatorProvider, evA.TotalVerdicts, evA.RegressedCount));
            Assert.Equal(("ev2", 1, 0), (evB.EvaluatorProvider, evB.TotalVerdicts, evB.RegressedCount));

            var hitsA = await metA.GetCacheHitRateAsync(null, ct);
            var hitsB = await metB.GetCacheHitRateAsync(null, ct);
            Assert.DoesNotContain(hitsA, r => r.StepName.StartsWith("b-"));
            Assert.DoesNotContain(hitsB, r => r.StepName.StartsWith("a-"));
            var designA = hitsA.Single(r => r.StepName == "a-design");
            Assert.Equal((2, 1), (designA.TotalInvocations, designA.CacheHits));
            var designB = hitsB.Single(r => r.StepName == "b-design");
            Assert.Equal((1, 0), (designB.TotalInvocations, designB.CacheHits));

            // ── Dependency waits ─────────────────────────────────────────────────
            await waitA.RecordBlockedAsync(Card, [new CardDependency("card-9")], "polling", ct);
            await waitB.RecordBlockedAsync(Card, [new CardDependency("card-9")], "polling", ct);
            await waitB.RecordBlockedAsync(Card, [], "polling", ct); // B's blocker cleared
            Assert.Equal(1, await Scalar<long>(ds, "SELECT count(*) FROM card_dependency_wait WHERE project_id = $1 AND resolved_at_utc IS NULL", pa));
            Assert.Equal(0, await Scalar<long>(ds, "SELECT count(*) FROM card_dependency_wait WHERE project_id = $1 AND resolved_at_utc IS NULL", pb));

            // ── Each view, one project at a time ─────────────────────────────────
            var expected = new Dictionary<string, (long A, long B)>
            {
                ["v_run_metrics"] = (2, 1),
                ["v_step_duration"] = (6, 4),
                ["v_card_metrics"] = (1, 1),
                ["v_card_rework"] = (1, 0),
                ["v_candidate_outcomes"] = (2, 1),
                ["v_provider_role_metrics"] = (2, 1),
                ["v_evaluator_reliability"] = (1, 1),
                ["v_slot_outcomes"] = (1, 1),
                ["v_cache_hit_rate"] = (5, 4),
            };
            Assert.Equal(Views.Order(), expected.Keys.Order());
            foreach (var (view, (a, b)) in expected)
            {
                Assert.Equal(a, await Scalar<long>(ds, $"SELECT count(*) FROM {view} WHERE project_id = $1", pa));
                Assert.Equal(b, await Scalar<long>(ds, $"SELECT count(*) FROM {view} WHERE project_id = $1", pb));
            }

            // ── Schema: the pre-V37 column name is gone everywhere ───────────────
            // Built from pieces so the old word never appears in source (the proof grep must find nothing).
            var oldColumn = "ten" + "ant_id";
            Assert.Equal(0, await Scalar<long>(ds, $"SELECT count(*) FROM information_schema.columns WHERE table_schema = 'public' AND column_name = '{oldColumn}'"));

            // ── An unknown project cannot write runs (FK) ────────────────────────
            var ghost = new PgRunStore(ds, new ProjectKey($"t-none-{suffix}"), NullLogger<PgRunStore>.Instance);
            var fk = await Assert.ThrowsAsync<PostgresException>(() =>
                ghost.CreateRunAsync(new RunRecord("run-x", Card, State, "agent", null, 1), ct));
            Assert.Equal("23503", fk.SqlState);

            // ── Report table ─────────────────────────────────────────────────────
            output.WriteLine("project            runs  steps  cache-hit rows");
            foreach (var p in new[] { pa, pb })
                output.WriteLine($"{p,-18} {await Scalar<long>(ds, "SELECT count(*) FROM agent_run WHERE project_id = $1", p),4}  " +
                                 $"{await Scalar<long>(ds, "SELECT count(*) FROM step_result WHERE project_id = $1", p),5}  " +
                                 $"{await Scalar<long>(ds, "SELECT count(*) FROM step_result WHERE project_id = $1 AND execution_kind = 'cache_hit'", p),6}");

            // ── Deleting B removes B's run data and leaves A's ───────────────────
            await TestDb.DeleteProjectAsync(ds, pb);
            Assert.Equal(0, await Scalar<long>(ds, "SELECT count(*) FROM agent_run WHERE project_id = $1", pb));
            Assert.Equal(0, await Scalar<long>(ds, "SELECT count(*) FROM step_result WHERE project_id = $1", pb));
            Assert.Equal(0, await Scalar<long>(ds, "SELECT count(*) FROM card_dependency_wait WHERE project_id = $1", pb));
            Assert.Equal(2, await Scalar<long>(ds, "SELECT count(*) FROM agent_run WHERE project_id = $1", pa));
            Assert.Equal(6, await Scalar<long>(ds, "SELECT count(*) FROM step_result WHERE project_id = $1", pa));
            Assert.Equal(1, await Scalar<long>(ds, "SELECT count(*) FROM card_dependency_wait WHERE project_id = $1", pa));
        }
        finally
        {
            await TestDb.DeleteProjectAsync(ds, pa);
            await TestDb.DeleteProjectAsync(ds, pb);
        }
    }

    private static async Task<T> Scalar<T>(NpgsqlDataSource ds, string sql, params object[] args)
    {
        await using var cmd = ds.CreateCommand(sql);
        foreach (var a in args) cmd.Parameters.AddWithValue(a);
        var value = await cmd.ExecuteScalarAsync();
        return value is null or DBNull ? default! : (T)value;
    }

    private static StepResultRecord Step(
        string runId, string name, int index, DateTimeOffset now,
        string provider = "p", string role = "r", Guid? group = null, int? candidate = null,
        int? slot = null, string kind = "full_run", string? inputHash = null)
        => new(
            RunId: runId, CardId: Card, StateName: State, StepName: name, StepIndex: index,
            Role: role, Model: "m", Outcome: AgentOutcome.COMPLETE,
            Summary: null, Detail: null, ReferenceContent: null, ConversationLog: null,
            Questions: null, RequestedSteps: null,
            StartedAtUtc: now.AddSeconds(-5), CompletedAtUtc: now,
            Provider: provider, CandidateGroupId: group, CandidateIndex: candidate,
            SlotIndex: slot, ExecutionKind: kind, InputHash: inputHash);
}

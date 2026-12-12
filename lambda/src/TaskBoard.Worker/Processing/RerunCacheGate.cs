using System.Text.Json;
using TaskBoard.Board.Sections;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Processing;

/// <summary>
/// Deterministic-skip cache decision (rerun redesign Problem 1). Decides
/// whether a step can be skipped based on a hash comparison: if the prior
/// run's input bundle is byte-identical to this run's, AND the prior
/// section's output is still in the card body, skip the agent invocation
/// and reuse the prior <c>step_result</c>. Replaced the previous
/// LLM-judgment fast-path entirely.
///
/// <para>
/// This service is wired through DI and consulted by <see cref="AgentRunner"/>
/// at the head of every step. It computes the current input hash regardless
/// of cache availability so the hash can be persisted on the step_result
/// row whether the cache hit or missed — populating it makes future runs'
/// cache decisions cheap.
/// </para>
/// </summary>
public sealed class RerunCacheGate(
    IRunStore runStore,
    ILogger<RerunCacheGate> logger)
{
    /// <summary>
    /// Evaluates the cache decision for a step. Always returns the current
    /// input hash (so the caller can persist it); the <see cref="CacheGateResult.IsHit"/>
    /// flag indicates whether the agent invocation can be skipped.
    /// </summary>
    /// <param name="inputs">Brief, comments, the sections the step reads, step config and prompts (see <see cref="InputHashInputs"/>).</param>
    /// <param name="ownSection">The section this step writes, as it is now (null when it has none yet or the step writes none).</param>
    /// <param name="state">The workflow state being executed.</param>
    /// <param name="step">The step within the state.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Hit: a prior COMPLETE exists, the input hashes are equal, and either the prior run recorded no section
    /// or that section still exists. An owner edit of the step's own section does not re-run it (steps that
    /// read it re-run); deleting the section does.
    /// </remarks>
    public async Task<CacheGateResult> EvaluateAsync(
        string cardId,
        InputHashInputs inputs,
        CardSection? ownSection,
        WorkflowState state,
        WorkflowStep step,
        CancellationToken ct)
    {
        var currentInputHash = RerunHashBuilder.ComputeInputHash(inputs);
        var currentSectionHash = ownSection?.ContentHash;

        // Look up prior COMPLETE.
        var prior = await runStore.GetMostRecentCompleteForStepAsync(
            cardId, state.Name, step.Name, ct);
        if (prior is null)
        {
            logger.LogDebug(
                "Cache miss for step '{Step}' on card {Card}: no prior COMPLETE",
                step.Name, cardId);
            return new CacheGateResult(IsHit: false, currentInputHash, currentSectionHash, Source: null);
        }

        // Hash mismatch → miss. Common cases: the brief or a comment changed, a section the step reads
        // changed, the workflow config changed.
        if (!StringEquals(prior.InputHash, currentInputHash))
        {
            logger.LogInformation(
                "Cache miss for step '{Step}' on card {Card}: input_hash differs (prior={Prior}, current={Current})",
                step.Name, cardId,
                ShortHash(prior.InputHash), ShortHash(currentInputHash));
            return new CacheGateResult(IsHit: false, currentInputHash, currentSectionHash, Source: null);
        }

        // The step wrote a section last time and it is gone now → miss (re-write it).
        if (prior.SectionOutputHash is not null && ownSection is null)
        {
            logger.LogInformation(
                "Cache miss for step '{Step}' on card {Card}: its section no longer exists",
                step.Name, cardId);
            return new CacheGateResult(IsHit: false, currentInputHash, currentSectionHash, Source: null);
        }

        // Hit.
        logger.LogInformation(
            "Cache HIT for step '{Step}' on card {Card}: reusing run {SourceRun} (completed {Completed})",
            step.Name, cardId, prior.RunId, prior.CompletedAtUtc);
        return new CacheGateResult(IsHit: true, currentInputHash, currentSectionHash, Source: prior);
    }

    /// <summary>
    /// Builds the JSON serialization of a step + role + state-level provider
    /// params for the input hash. Comprehensive enough that any meaningful
    /// change to the agent's approach invalidates the cache: provider,
    /// model, state-level providerParams, candidate / slot config, retry
    /// policy, prompt file references.
    /// </summary>
    public static string SerializeStepConfig(
        WorkflowStep step, WorkflowRole role, IReadOnlyDictionary<string, string>? stateProviderParams)
    {
        var bundle = new
        {
            step = new
            {
                name = step.Name,
                role = step.Role,
                taskPrompt = step.TaskPrompt,
                taskPromptFile = step.TaskPromptFile,
                section = step.SectionKey,
                // null (everything visible) and an explicit list are different configurations.
                // A set: order and duplicates don't matter. Omitted (null, dropped from the JSON) stays distinct from [].
                reads = step.Reads?.Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToArray(),
                // null when unset, so caches written before P3-4 still hit.
                readsUntrusted = step.ReadsUntrusted?.Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToArray(),
                writesSection = step.WritesDescriptionSection,
                generationConfig = step.GenerationConfig,
                candidates = step.Candidates,
                evaluator = step.Evaluator,
                slots = step.Slots,
            },
            role = new
            {
                provider = role.Provider,
                model = role.Model,
                systemPromptFile = role.SystemPromptFile,
                // null when unset, so caches written before P3-2 still hit.
                builtInTools = role.BuiltInTools,
            },
            stateProviderParams,
        };
        return JsonSerializer.Serialize(bundle, _jsonOpts);
    }

    /// <summary>
    /// Builds the JSON serialization of a gate-check + role + state-level
    /// provider params for the gate cache key. Mirrors
    /// <see cref="SerializeStepConfig"/> but for gate-shaped steps.
    /// Provider / model / prompt file changes invalidate the gate cache.
    /// </summary>
    public static string SerializeGateConfig(
        GateCheckConfig gateCheck, WorkflowRole role,
        IReadOnlyDictionary<string, string>? stateProviderParams,
        int diffThresholdBytes)
    {
        var bundle = new
        {
            gate = new
            {
                role = gateCheck.Role,
                taskPromptFile = gateCheck.TaskPromptFile,
                taskPrompt = gateCheck.TaskPrompt,
                maxDiffChars = gateCheck.MaxDiffChars,
                maxRetries = gateCheck.MaxRetries,
                diffThresholdBytes,
            },
            role = new
            {
                provider = role.Provider,
                model = role.Model,
                systemPromptFile = role.SystemPromptFile,
            },
            stateProviderParams,
        };
        return JsonSerializer.Serialize(bundle, _jsonOpts);
    }

    /// <summary>
    /// Cache decision for the gate check. Mirrors <see cref="EvaluateAsync"/>
    /// but adapted for gate-shaped steps: there's no managed step section
    /// owned by the gate (gates don't write the description), so the section
    /// drift check is skipped — the input-hash match is the only signal.
    /// <para>
    /// Inputs to the hash bundle:
    /// </para>
    /// <list type="bullet">
    ///   <item>operator-authored description prefix</item>
    ///   <item>operator comments (the board returns conversation only)</item>
    ///   <item>upstream <c>section_output_hash</c> values from main steps that already ran</item>
    ///   <item>gate config JSON (provider/model/prompt files/diff threshold)</item>
    ///   <item>gate system prompt contents</item>
    ///   <item>fully resolved gate task prompt (placeholders substituted, including the diff and step history) — this folds the diff and persisted step records into the bundle without enumerating them separately</item>
    /// </list>
    /// </summary>
    public async Task<CacheGateResult> EvaluateGateAsync(
        string cardId,
        WorkflowState state,
        InputHashInputs inputs,
        CancellationToken ct)
    {
        var currentInputHash = RerunHashBuilder.ComputeInputHash(inputs);

        // Gate cache key uses the canonical step_name "gate_check"; uniqueness
        // across states comes from state_name, which is part of the lookup.
        var prior = await runStore.GetMostRecentCompleteForStepAsync(
            cardId, state.Name, "gate_check", ct);
        if (prior is null)
        {
            logger.LogDebug(
                "Gate cache miss for state '{State}' on card {Card}: no prior COMPLETE gate",
                state.Name, cardId);
            return new CacheGateResult(IsHit: false, currentInputHash, CurrentSectionOutputHash: null, Source: null);
        }

        if (!StringEquals(prior.InputHash, currentInputHash))
        {
            logger.LogInformation(
                "Gate cache miss for state '{State}' on card {Card}: input_hash differs (prior={Prior}, current={Current})",
                state.Name, cardId,
                ShortHash(prior.InputHash), ShortHash(currentInputHash));
            return new CacheGateResult(IsHit: false, currentInputHash, CurrentSectionOutputHash: null, Source: null);
        }

        logger.LogInformation(
            "Gate cache HIT for state '{State}' on card {Card}: reusing run {SourceRun} (completed {Completed})",
            state.Name, cardId, prior.RunId, prior.CompletedAtUtc);
        return new CacheGateResult(IsHit: true, currentInputHash, CurrentSectionOutputHash: null, Source: prior);
    }

    private static readonly JsonSerializerOptions _jsonOpts = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static bool StringEquals(string? a, string? b)
        => string.Equals(a, b, StringComparison.Ordinal);

    private static string ShortHash(string? h)
        => string.IsNullOrEmpty(h) ? "(null)" : (h.Length > 8 ? h[..8] : h);
}

/// <summary>
/// Outcome of a <see cref="RerunCacheGate.EvaluateAsync"/> call. The current
/// hashes are returned regardless of cache hit/miss so the caller can
/// persist them on the step_result row.
/// </summary>
public sealed record CacheGateResult(
    bool IsHit,
    string CurrentInputHash,
    string? CurrentSectionOutputHash,
    CacheCandidateRecord? Source);

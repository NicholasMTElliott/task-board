using TaskBoard.Board.Sections;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Configuration;

namespace TaskBoard.Worker.Models;

public static class WorkflowConfigValidator
{
    /// <summary>
    /// Validates a role's <see cref="WorkflowRole.Fallbacks"/> chain (if any).
    /// Errors:
    /// <list type="bullet">
    ///   <item>Each fallback's <c>provider</c> must be non-empty.</item>
    ///   <item>Each fallback's <c>provider</c> must be a recognised executor key
    ///         (per <see cref="StartupConfigValidator.KnownProviders"/>).
    ///         A typo here would surface as a runtime resolver miss when the
    ///         fallback fires — possibly hours into a polling run.</item>
    ///   <item><c>fallbackOn</c> without any fallbacks is invalid because it can
    ///         never take effect.</item>
    /// </list>
    /// </summary>
    private static void ValidateRoleFallback(string roleId, WorkflowRole role, List<string> errors)
    {
        errors.AddRange(BuiltInToolPolicy.Validate(roleId, role.BuiltInTools));

        if (role.Fallbacks is { Count: > 0 } fallbacks)
        {
            for (var i = 0; i < fallbacks.Count; i++)
            {
                var fb = fallbacks[i];
                if (string.IsNullOrWhiteSpace(fb.Provider))
                {
                    errors.Add($"Role '{roleId}' fallback #{i} has an empty provider.");
                    continue;
                }

                if (StartupConfigValidator.RemovedProviderMessage(fb.Provider) is not null)
                    continue; // reported once, with the migration message, by Validate

                if (!StartupConfigValidator.KnownProviders.Contains(
                        fb.Provider.Trim().ToLowerInvariant()))
                {
                    errors.Add(
                        $"Role '{roleId}' fallback #{i} references unknown provider '{fb.Provider}'. " +
                        $"Accepted values: {string.Join(", ", StartupConfigValidator.KnownProviders)}.");
                }
            }
        }

        if (role.FallbackOn is { Count: > 0 })
        {
            if ((role.Fallbacks is null or { Count: 0 }))
            {
                errors.Add(
                    $"Role '{roleId}' has fallbackOn set but no fallbacks declared. The set would " +
                    "never apply — either add fallbacks or remove fallbackOn.");
            }

            if (role.FallbackOn.Contains(FailureReason.RATE_LIMIT))
            {
                errors.Add(
                    $"Role '{roleId}' lists RATE_LIMIT in fallbackOn. A usage limit is now decided by onQuotaOut: remove RATE_LIMIT " +
                    "from fallbackOn and set \"onQuotaOut\": \"substitute\" for the old behaviour (fall back at once and say so), " +
                    "\"ask\" to let the owner choose, or leave the default \"wait\".");
            }
        }

        if (!string.IsNullOrWhiteSpace(role.OnQuotaOut))
        {
            var policy = role.OnQuotaOut.Trim().ToLowerInvariant();
            if (!TaskBoard.Board.Quota.QuotaPolicy.IsValid(policy))
            {
                errors.Add($"Role '{roleId}' has onQuotaOut '{role.OnQuotaOut}'. Accepted values: wait, ask, substitute.");
            }
            else if (policy != TaskBoard.Board.Quota.QuotaPolicy.Wait)
            {
                var family = TaskBoard.Board.Quota.QuotaFamily.Of(role.Provider);
                var hasOther = (role.Fallbacks ?? []).Any(f => TaskBoard.Board.Quota.QuotaFamily.Of(f.Provider) != family);
                if (!hasOther)
                {
                    errors.Add(
                        $"Role '{roleId}' sets onQuotaOut '{policy}' but has no fallback on another provider, so there is nothing to " +
                        "substitute. Add a fallback on another provider, or use onQuotaOut \"wait\".");
                }
            }
        }
    }

    /// <summary>
    /// Quota rules that need the whole config (P4-3): <c>substitute</c> is refused on roles that steps with slots or
    /// candidates use (the slot chain is its own substitution); a state that mixes <c>ask</c>/<c>substitute</c> roles with
    /// same-family roles that cannot substitute never asks, which is easy to miss.
    /// </summary>
    private static void ValidateQuotaUse(WorkflowConfig config, List<string> errors)
    {
        foreach (var (stateId, state) in config.States)
        {
            foreach (var step in state.Steps ?? [])
            {
                if (step.GetEffectiveSlots().Count == 0) continue;
                if (config.Roles.TryGetValue(step.Role, out var r)
                    && r.EffectiveOnQuotaOut == TaskBoard.Board.Quota.QuotaPolicy.Substitute)
                {
                    errors.Add(
                        $"State '{stateId}' step '{step.Name}' uses slots or candidates, so its role '{step.Role}' cannot set " +
                        "onQuotaOut \"substitute\": the slots are the fallback chain. Use \"wait\" for the role.");
                }
            }
        }
    }

    /// <summary>
    /// An evaluator falls back by itself under <c>substitute</c> (its own loop in CandidateExecutor, which says so in the history),
    /// but a plan never swaps it, so <c>ask</c> (the owner's choice is carried out by a plan) is refused there. The merge resolver is
    /// needed only on a conflict and is never held or swapped for quota, so any policy but <c>wait</c> is refused.
    /// </summary>
    private static void ValidateQuotaRoleUse(WorkflowConfig config, List<string> errors)
    {
        foreach (var (stateId, state) in config.States)
            foreach (var step in state.Steps ?? [])
                foreach (var slot in step.GetEffectiveSlots())
                    if (slot.Evaluator is { } ev && config.Roles.TryGetValue(ev.Role, out var evRole)
                        && evRole.EffectiveOnQuotaOut == TaskBoard.Board.Quota.QuotaPolicy.Ask)
                        errors.Add($"State '{stateId}' step '{step.Name}': evaluator role '{ev.Role}' cannot set onQuotaOut \"ask\" (a plan never swaps an evaluator). Use \"substitute\" or \"wait\".");

        if (config.MergeResolution is { } merge && config.Roles.TryGetValue(merge.Role, out var mergeRole)
            && mergeRole.EffectiveOnQuotaOut != TaskBoard.Board.Quota.QuotaPolicy.Wait)
            errors.Add($"The merge resolver role '{merge.Role}' cannot set onQuotaOut \"{mergeRole.EffectiveOnQuotaOut}\": it is needed only on a merge conflict, so a quota never holds or swaps it. Use \"wait\".");
    }

    private static void AuditQuota(WorkflowConfig config, List<string> warnings)
    {
        foreach (var (roleId, role) in config.Roles)
        {
            if (role.Fallbacks is { Count: > 0 } && string.IsNullOrWhiteSpace(role.OnQuotaOut))
                warnings.Add($"Role '{roleId}' has fallbacks and no onQuotaOut: a usage limit now waits instead of falling back. Set \"onQuotaOut\": \"substitute\" or \"ask\" to use the fallbacks on a limit.");
            if (!string.IsNullOrWhiteSpace(role.OnQuotaOut) && TaskBoard.Board.Quota.QuotaFamily.Of(role.Provider) is null)
                warnings.Add($"Role '{roleId}' sets onQuotaOut but its provider '{role.Provider}' has no usage limit to wait for. It is ignored.");
        }

        foreach (var (stateId, state) in config.States)
        {
            var spec = TaskBoard.Worker.Processing.QuotaSpecs.For(config, state);
            foreach (var group in spec.Roles.Where(r => !r.Chain && r.Families.Count == 1).GroupBy(r => r.Families[0]))
            {
                var roles = group.ToList();
                var wants = roles.Any(r => r.Policy != TaskBoard.Board.Quota.QuotaPolicy.Wait);
                var cannot = roles.Any(r => !r.FallbackFamilies.Any(f => f is null || f != group.Key));
                if (wants && cannot)
                    warnings.Add($"State '{stateId}' mixes roles that ask or substitute with {group.Key} roles that have no fallback on another provider. The state can never substitute, so it only waits.");
            }
        }
    }
    private static readonly System.Text.RegularExpressions.Regex SectionKeyPattern =
        new("^[a-z][a-z0-9_-]{0,62}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex PriorityLiteral =
        new("^[Pp][0-9]$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private const string TypeLabelMessage =
        "Card type is a field now. Use { \"type\": \"field\", \"field\": \"type\", ... }.";

    private static bool IsTypeLabel(string? value) =>
        value is not null && value.StartsWith("type:", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] ClaudeFamilyProviders = ["claude-cli", "docker-claude-cli", "docker-claude-qwen"];

    /// <summary>
    /// Untrusted-step rules (P3-2, R1). A step marked <c>untrusted</c> reads outside content, so everything around it is
    /// pinned: it writes a section and makes no cards; it is alone in a plain discard state (no gate, optional steps, slots);
    /// its role is Claude-family without <c>Bash</c> or <c>NotebookEdit</c> (Codex runs with a shell); and COMPLETE leads only
    /// to an owner gate. A later step names the section in <c>reads</c> to opt in.
    /// </summary>
    private static void ValidateUntrustedSteps(WorkflowConfig config, List<string> errors)
    {
        foreach (var (stateId, state) in config.States)
        {
            foreach (var step in state.Steps ?? [])
            {
                if (!step.Untrusted) continue;
                var where = $"State '{stateId}' step '{step.Name}' is untrusted:";

                if (step.WritesDescriptionSection == false)
                    errors.Add($"{where} it must write a section (writesDescriptionSection can't be false), or its output goes nowhere.");
                if (step.GenerationConfig is not null)
                    errors.Add($"{where} it can't have generationConfig (an untrusted step creates no cards).");
                if (step.ProducesContract || step.ProducesFixes)
                    errors.Add($"{where} it can't be producesContract or producesFixes.");
                if (step.GetEffectiveSlots().Count > 0 || step.Candidates is { Count: > 0 } || step.Slots is { Count: > 0 })
                    errors.Add($"{where} it can't use candidates or slots.");

                if ((state.Steps?.Count ?? 0) != 1)
                    errors.Add($"{where} it must be the only step of its state.");
                if (!string.Equals(state.GateType, GateTypes.AgentRun, StringComparison.OrdinalIgnoreCase))
                    errors.Add($"{where} its state must have gateType agent_run.");
                if (!string.Equals(state.GitBehavior ?? "discard", "discard", StringComparison.OrdinalIgnoreCase))
                    errors.Add($"{where} its state must have gitBehavior discard.");
                if (state.GateCheck is not null)
                    errors.Add($"{where} its state can't have a gateCheck.");
                if (state.OptionalSteps is { Count: > 0 })
                    errors.Add($"{where} its state can't have optionalSteps.");
                if (config.States.Values.Count(s => string.Equals(s.Name, state.Name, StringComparison.OrdinalIgnoreCase)) > 1)
                    errors.Add($"{where} its state name '{state.Name}' must be unique in the workflow.");

                if (config.Roles.TryGetValue(step.Role, out var role))
                {
                    var providers = new List<string> { role.Provider };
                    providers.AddRange((role.Fallbacks ?? []).Select(f => f.Provider));
                    foreach (var provider in providers.Where(p => !ClaudeFamilyProviders.Contains(p?.Trim().ToLowerInvariant() ?? "")))
                        errors.Add($"{where} role '{step.Role}' uses provider '{provider}'; only Claude-family providers ({string.Join(", ", ClaudeFamilyProviders)}) are allowed (Codex runs with a shell).");
                    foreach (var banned in new[] { "Bash", "NotebookEdit" }.Where(t => role.EffectiveBuiltInTools.Contains(t)))
                        errors.Add($"{where} role '{step.Role}' has {banned} in its tools. Set builtInTools on the role without it (for example [\"Read\", \"Grep\", \"Glob\"]).");
                }

                var completeColumn = state.Transitions.GetValueOrDefault(TransitionKeys.Complete)?.Column;
                if (string.IsNullOrWhiteSpace(completeColumn))
                {
                    errors.Add($"{where} its state needs a COMPLETE transition to an owner gate (a manual_gate column).");
                }
                else
                {
                    var targets = config.FindStatesByColumn(completeColumn);
                    if (targets.Count == 0 || targets.Any(t => !string.Equals(t.GateType, GateTypes.ManualGate, StringComparison.OrdinalIgnoreCase)))
                        errors.Add($"{where} COMPLETE must lead to an owner gate: column '{completeColumn}' has to be a manual_gate column (no agent may pick the card up straight after outside content was read).");
                }

                // Every other outcome (ERROR, NEEDS_INFO, GATE_FAIL, anything else) must also stop at a column no agent polls.
                foreach (var (outcome, target) in state.Transitions)
                {
                    if (string.Equals(outcome, TransitionKeys.Complete, StringComparison.OrdinalIgnoreCase)) continue;
                    var column = target?.Column;
                    if (string.IsNullOrWhiteSpace(column)) continue;
                    var landing = config.FindStatesByColumn(column);
                    if (landing.Any(t => !IsRestingGate(t.GateType)))
                        errors.Add($"{where} {outcome} leads to column '{column}', which an agent could pick up. Every outcome of an untrusted state must lead to a column whose states are manual_gate, holding or terminal.");
                }

                // Reads of an untrusted key by a step with slots or candidates would put it in front of several agents.
                if (step.SectionKey is { } fencedKey)
                {
                    foreach (var (otherId, other) in config.States)
                    foreach (var reader in other.Steps ?? [])
                        if ((reader.Reads?.Contains(fencedKey) ?? false)
                            && (reader.Candidates is { Count: > 0 } || reader.Slots is { Count: > 0 }))
                            errors.Add($"{where} state '{otherId}' step '{reader.Name}' reads '{fencedKey}' but uses candidates or slots; an untrusted section can only be read by a single-agent step.");
                }
            }

            foreach (var opt in state.OptionalSteps ?? [])
                if (opt.Untrusted)
                    errors.Add($"State '{stateId}' optional step '{opt.Name}': untrusted is only allowed on main steps.");
            if (state.GateCheck is { Untrusted: true })
                errors.Add($"State '{stateId}' gateCheck: untrusted is only allowed on main steps.");
        }
    }

    /// <summary>
    /// <c>readsUntrusted</c> (P3-4, A19): every key is the section of an untrusted step; the reader is not itself untrusted
    /// and uses no slots or candidates (one agent only sees outside text).
    /// </summary>
    private static void ValidateReadsUntrusted(WorkflowConfig config, List<string> errors)
    {
        var untrustedKeys = config.UntrustedSectionKeys();
        foreach (var (stateId, state) in config.States)
        foreach (var step in state.Steps ?? [])
        {
            if (step.ReadsUntrusted is not { } keys) continue;
            var where = $"State '{stateId}' step '{step.Name}' readsUntrusted:";
            if (step.Untrusted) errors.Add($"{where} an untrusted step can't read another untrusted section.");
            if (step.GetEffectiveSlots().Count > 0 || step.Candidates is { Count: > 0 } || step.Slots is { Count: > 0 })
                errors.Add($"{where} it can't be used with candidates or slots; an untrusted section can only be read by a single-agent step.");
            foreach (var key in keys)
                if (!untrustedKeys.Contains(key))
                    errors.Add($"{where} '{key}' is not the section of an untrusted step.");
        }
    }

    /// <summary>
    /// Tool-role rules (P3-3). A role with <c>tools.allow</c> hands its agent MCP tools, some of which read the web, so the role
    /// is pinned: Claude provider with no fallback to anything else, no Bash or NotebookEdit, permission mode that auto-approves
    /// the MCP tools, and it may be used only as the main step of an untrusted state with gitBehavior discard
    /// (never a gate, optional step, evaluator, candidate, slot or merge resolver).
    /// </summary>
    private static void ValidateToolRoles(WorkflowConfig config, List<string> errors)
    {
        var toolRoles = config.Roles.Where(r => r.Value.Tools is not null).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (roleId, role) in config.Roles)
        {
            errors.AddRange(RoleTools.Validate(roleId, role.Tools));
            if (role.Tools is not { Any: true } tools) continue;

            var provider = role.Provider?.Trim().ToLowerInvariant() ?? "";
            if (provider is not ("claude-cli" or "docker-claude-cli"))
                errors.Add($"Role '{roleId}' has tools but provider '{role.Provider}'; tool roles use claude-cli or docker-claude-cli (the tool token reaches only that executor).");
            if (role.Fallbacks is { Count: > 0 })
                errors.Add($"Role '{roleId}' has tools and fallbacks; a tool role can't fall back to another provider.");
            foreach (var banned in new[] { "Bash", "NotebookEdit" }.Where(t => role.EffectiveBuiltInTools.Contains(t)))
                errors.Add($"Role '{roleId}' has tools and {banned} in its built-in tools. Set builtInTools on the role without it (for example [\"Read\", \"Grep\", \"Glob\"]).");
        }
        if (toolRoles.Count == 0) return;

        void Refuse(string roleId, string where) =>
            errors.Add($"Role '{roleId}' has tools, so only an untrusted step may use it; {where} uses it.");

        foreach (var (stateId, state) in config.States)
        {
            foreach (var step in state.Steps ?? [])
            {
                if (toolRoles.Contains(step.Role))
                {
                    if (!step.Untrusted) Refuse(step.Role, $"state '{stateId}' step '{step.Name}' is not untrusted but");
                    else
                    {
                        if (!string.Equals(state.GitBehavior ?? "discard", "discard", StringComparison.OrdinalIgnoreCase))
                            errors.Add($"State '{stateId}' step '{step.Name}' uses tool role '{step.Role}': its state must have gitBehavior discard.");
                        var permission = state.ProviderParams?.GetValueOrDefault("permissionMode");
                        if (string.Equals(permission, "none", StringComparison.OrdinalIgnoreCase))
                            errors.Add($"State '{stateId}' step '{step.Name}' uses tool role '{step.Role}': providerParams permissionMode can't be 'none' (the MCP tools would never be approved).");
                    }
                }
                if (step.Evaluator is { } legacy && toolRoles.Contains(legacy.Role)) Refuse(legacy.Role, $"state '{stateId}' step '{step.Name}' evaluator");
                foreach (var slot in step.Slots ?? [])
                    if (slot?.Evaluator is { } e && toolRoles.Contains(e.Role)) Refuse(e.Role, $"state '{stateId}' step '{step.Name}' slot evaluator");
            }
            foreach (var opt in state.OptionalSteps ?? [])
                if (toolRoles.Contains(opt.Role)) Refuse(opt.Role, $"state '{stateId}' optional step '{opt.Name}'");
            if (state.GateCheck is { } gate && toolRoles.Contains(gate.Role)) Refuse(gate.Role, $"state '{stateId}' gateCheck");
        }
        if (config.MergeResolution is { } merge && toolRoles.Contains(merge.Role)) Refuse(merge.Role, "mergeResolution");
    }

    private static bool IsRestingGate(string? gateType) =>
        string.Equals(gateType, GateTypes.ManualGate, StringComparison.OrdinalIgnoreCase)
        || string.Equals(gateType, GateTypes.Holding, StringComparison.OrdinalIgnoreCase)
        || string.Equals(gateType, GateTypes.Terminal, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Section rules (B5): every main step's <see cref="WorkflowStep.SectionKey"/> is a valid key and unique across the
    /// workflow; <c>section</c> needs <c>writesDescriptionSection</c> not false; <c>reads</c> names a section some step
    /// writes, never the step's own and never a later step's in the same state.
    /// </summary>
    private static void ValidateSections(WorkflowConfig config, List<string> errors)
    {
        var writers = new Dictionary<string, string>(StringComparer.Ordinal);
        var optionalKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (stateId, state) in config.States)
        {
            foreach (var opt in state.OptionalSteps ?? [])
            {
                if (string.IsNullOrWhiteSpace(opt.Name))
                    continue;
                optionalKeys.Add($"optional:{opt.Name}");
                if (opt.WritesDescriptionSection != false && !SectionText.KeyPattern.IsMatch($"optional:{opt.Name}"))
                    errors.Add($"State '{stateId}' optional step '{opt.Name}' cannot write a section: the key 'optional:{opt.Name}' is not valid " +
                        "(lower-case letters, digits, '_' or '-'). Rename it or set writesDescriptionSection to false.");
            }

            foreach (var step in state.Steps ?? [])
            {
                if (step.Section is not null && step.WritesDescriptionSection == false)
                    errors.Add($"State '{stateId}' step '{step.Name}' sets section but writesDescriptionSection is false.");

                var key = step.SectionKey;
                if (key is null) continue;
                if (!SectionKeyPattern.IsMatch(key))
                {
                    errors.Add($"State '{stateId}' step '{step.Name}' section key '{key}' is not valid " +
                        "(lower-case letters, digits, '_' or '-'); set \"section\" explicitly.");
                    continue;
                }
                if (writers.TryGetValue(key, out var other))
                    errors.Add($"Section key '{key}' is written by both {other} and state '{stateId}' step '{step.Name}'. Set a distinct \"section\".");
                else
                    writers[key] = $"state '{stateId}' step '{step.Name}'";
            }
        }

        foreach (var (stateId, state) in config.States)
        {
            var steps = state.Steps ?? [];
            for (var i = 0; i < steps.Count; i++)
            {
                var step = steps[i];
                if (step.Reads is null) continue;
                var laterKeys = steps.Skip(i + 1).Select(s => s.SectionKey).Where(k => k is not null).ToHashSet();
                foreach (var read in step.Reads)
                {
                    if (read == step.SectionKey)
                        errors.Add($"State '{stateId}' step '{step.Name}' reads its own section '{read}'.");
                    else if (laterKeys.Contains(read))
                        errors.Add($"State '{stateId}' step '{step.Name}' reads '{read}', which is written by a later step in the same state.");
                    else if (!writers.ContainsKey(read) && !optionalKeys.Contains(read))
                        errors.Add($"State '{stateId}' step '{step.Name}' reads '{read}', which no step writes.");
                }
            }
        }
    }

    /// <summary>Typed card attributes (type, priority, estimate) in config literals: refuse <c>type:</c> labels, check values at load.</summary>
    private static void ValidateTypedLiterals(WorkflowConfig config, List<string> errors)
    {
        var typeKeys = config.CardTypes?.Keys.ToHashSet(StringComparer.Ordinal);

        void CheckValue(string where, string? field, string? value)
        {
            if (!CardFields.IsTyped(field) || string.IsNullOrEmpty(value) || value.Contains("{{", StringComparison.Ordinal))
                return;
            try
            {
                if (field!.Equals(CardFields.Priority, StringComparison.OrdinalIgnoreCase)) CardFields.ParsePriority(value);
                else if (field.Equals(CardFields.Estimate, StringComparison.OrdinalIgnoreCase)) CardFields.ParseEstimate(value);
                else
                {
                    var type = CardFields.ParseType(value);
                    if (typeKeys is not null && !typeKeys.Contains(type))
                        errors.Add($"{where}: card type '{value}' is not a key in cardTypes.");
                }
            }
            catch (ArgumentException ex)
            {
                errors.Add($"{where}: {ex.Message}");
            }
        }

        foreach (var (stateId, state) in config.States)
        {
            foreach (var (outcome, target) in state.Transitions)
            {
                foreach (var action in target.Actions)
                {
                    var where = $"State '{stateId}' ({state.Name}) transition '{outcome}' action '{action.Type}'";
                    if (action.Type is ActionTypes.AddLabel or ActionTypes.RemoveLabel && IsTypeLabel(action.Value))
                        errors.Add($"{where}: {TypeLabelMessage}");
                    if (action.Type == ActionTypes.SetField)
                        CheckValue(where, action.Field, action.Value);
                }
            }

            foreach (var filter in state.Filters ?? [])
            {
                var where = $"State '{stateId}' ({state.Name}) filter";
                if (filter.Type == FilterTypes.Label && IsTypeLabel(filter.Value))
                    errors.Add($"{where}: {TypeLabelMessage}");
                if (filter.Type == FilterTypes.Field && filter.Operator is FilterOperators.Equals or FilterOperators.NotEquals)
                    CheckValue(where, filter.Field, filter.Value);
            }

            foreach (var step in state.Steps ?? [])
            {
                if (step.GenerationConfig?.SetFields is not { } sets) continue;
                foreach (var (k, v) in sets)
                    CheckValue($"State '{stateId}' ({state.Name}) step '{step.Name}' generationConfig.setFields['{k}']", k, v);
            }
        }
    }

    // Only used to reject old configs with a clear message.
    private const string RemovedInProgressTransition = "IN_PROGRESS";
    private const string RemovedInProgressGate = "in_progress";

    private static readonly HashSet<string> KnownGateTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        GateTypes.AgentRun, GateTypes.SystemMerge, GateTypes.ChildrenComplete, GateTypes.StepLoop,
        GateTypes.ManualGate, GateTypes.ManualEntry,
        GateTypes.Holding, GateTypes.Terminal,
    };

    private static readonly HashSet<string> KnownGitBehaviors = new(StringComparer.OrdinalIgnoreCase)
    {
        "discard", "commit_only", "commit_and_push",
    };

    public static List<string> Validate(WorkflowConfig config, bool validatePolling = false)
    {
        var errors = new List<string>();

        if (config.States.Count == 0)
            errors.Add("States dictionary must not be empty.");

        if (config.Roles.Count == 0)
            errors.Add("Roles dictionary must not be empty.");

        // Role.model non-empty (weak check — don't validate model IDs)
        foreach (var (roleId, role) in config.Roles)
        {
            if (string.IsNullOrWhiteSpace(role.Model))
                errors.Add($"Role '{roleId}' has no model.");

            ValidateRoleFallback(roleId, role, errors);
            errors.AddRange(TaskBoard.Board.Capabilities.Requirements.Validate(role.Requires, $"Role '{roleId}' requires"));
        }
        ValidateQuotaUse(config, errors);
        ValidateQuotaRoleUse(config, errors);

        // Removed providers (docker-opencode, codex) fail with a migration message: roles,
        // candidates, slots, fallbacks and evaluators all come through here. One error per removed provider.
        foreach (var removed in config.GetAllReferencedProviders()
                     .Select(StartupConfigValidator.FindRemovedProvider)
                     .Where(r => r is not null)
                     .DistinctBy(r => r!.Provider)
                     .OrderBy(r => r!.Provider, StringComparer.OrdinalIgnoreCase))
        {
            errors.Add(removed!.Message);
        }

        // Track optional step names across the whole config (uniqueness)
        var globalOptionalNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (stateId, state) in config.States)
        {
            foreach (var step in state.Steps ?? [])
            {
                if (step.ProducesContract && step.ProducesFixes)
                    errors.Add($"State '{stateId}' step '{step.Name}' cannot set both producesContract and producesFixes.");
                if ((step.ProducesContract || step.ProducesFixes) && state.GateType != GateTypes.AgentRun)
                    errors.Add($"State '{stateId}' step '{step.Name}': producesContract/producesFixes need gateType agent_run.");
                if (step.ProducesFixes && !state.Transitions.ContainsKey(TransitionKeys.Rework))
                    errors.Add($"State '{stateId}' step '{step.Name}' sets producesFixes but the state has no REWORK transition.");
            }

            // B4: working columns are gone. Say so instead of reporting a generic unknown gateType.
            if (string.Equals(state.GateType, RemovedInProgressGate, StringComparison.OrdinalIgnoreCase))
                errors.Add($"State '{stateId}' ({state.Name}) has gateType 'in_progress'. Working columns were removed; delete this state.");
            if (state.Transitions.Keys.Any(k => string.Equals(k, RemovedInProgressTransition, StringComparison.OrdinalIgnoreCase)))
                errors.Add($"State '{stateId}' ({state.Name}) has an IN_PROGRESS transition. A card now stays in its column while a worker runs it; the claim shows it. Remove the IN_PROGRESS transition.");

            // gateType enum check
            if (!string.IsNullOrWhiteSpace(state.GateType) && !KnownGateTypes.Contains(state.GateType)
                && !string.Equals(state.GateType, RemovedInProgressGate, StringComparison.OrdinalIgnoreCase))
                errors.Add($"State '{stateId}' ({state.Name}) has unknown gateType '{state.GateType}'. Expected one of: {string.Join(", ", KnownGateTypes)}.");

            // gitBehavior enum check
            if (!string.IsNullOrWhiteSpace(state.GitBehavior) && !KnownGitBehaviors.Contains(state.GitBehavior))
                errors.Add($"State '{stateId}' ({state.Name}) has unknown gitBehavior '{state.GitBehavior}'. Expected one of: {string.Join(", ", KnownGitBehaviors)}.");

            // Legacy state-level shape rejection (v0.0.25+).
            // Pre-v0.0.25 a state could declare a single role + taskPrompt at
            // the state level and the runtime auto-normalised it into a
            // one-element steps array. The legacy shape is gone — every
            // agent_run state must declare a `steps` array. We surface the
            // error regardless of `gateType` because operators sometimes leave
            // these fields set on a state they later flipped to a different
            // gate type, and silent accept is the wrong behaviour.
            if (state.Role is { Length: > 0 })
                errors.Add(
                    $"State '{stateId}' ({state.Name}) has a top-level 'role' field. " +
                    "This legacy shape was removed in v0.0.25 — declare a 'steps' array instead. " +
                    "Move the role into a step entry: \"steps\": [{ \"name\": \"<step>\", \"role\": \"" + state.Role + "\", ... }].");

            if (state.TaskPrompt is { Length: > 0 })
                errors.Add(
                    $"State '{stateId}' ({state.Name}) has a top-level 'taskPrompt' field. " +
                    "This legacy shape was removed in v0.0.25 — declare a 'steps' array with the prompt on a step entry instead.");

            if (state.TaskPromptFile is { Length: > 0 })
                errors.Add(
                    $"State '{stateId}' ({state.Name}) has a top-level 'taskPromptFile' field. " +
                    "This legacy shape was removed in v0.0.25 — declare a 'steps' array with the prompt file on a step entry instead.");

            if (string.Equals(state.GateType, GateTypes.AgentRun, StringComparison.OrdinalIgnoreCase))
            {
                if (state.Steps is { Count: > 0 })
                {
                    // Multi-step validation
                    var stepNames = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var step in state.Steps)
                    {
                        if (string.IsNullOrWhiteSpace(step.Name))
                            errors.Add($"State '{stateId}' ({state.Name}) has a step with an empty name.");

                        if (!stepNames.Add(step.Name))
                            errors.Add($"State '{stateId}' ({state.Name}) has duplicate step name '{step.Name}'.");

                        if (string.IsNullOrWhiteSpace(step.Role))
                            errors.Add($"State '{stateId}' ({state.Name}) step '{step.Name}' has no role.");
                        else if (!config.Roles.ContainsKey(step.Role))
                            errors.Add($"State '{stateId}' ({state.Name}) step '{step.Name}' references role '{step.Role}' which does not exist in Roles.");

                        if (string.IsNullOrWhiteSpace(step.TaskPrompt) && string.IsNullOrWhiteSpace(step.TaskPromptFile))
                            errors.Add($"State '{stateId}' ({state.Name}) step '{step.Name}' has no taskPrompt or taskPromptFile.");
                    }

                    // Validate roles referenced by steps have system prompts
                    foreach (var step in state.Steps)
                    {
                        if (!string.IsNullOrWhiteSpace(step.Role) && config.Roles.TryGetValue(step.Role, out var stepRole))
                        {
                            if (string.IsNullOrWhiteSpace(stepRole.SystemPrompt) && string.IsNullOrWhiteSpace(stepRole.SystemPromptFile))
                                errors.Add($"Role '{step.Role}' has no systemPrompt or systemPromptFile.");
                        }
                    }
                }
                else
                {
                    // No legacy fallback: every agent_run state needs a steps array.
                    errors.Add(
                        $"State '{stateId}' ({state.Name}) is agent_run but has no 'steps' array. " +
                        "Declare at least one step: \"steps\": [{ \"name\": \"<step>\", \"role\": \"<role>\", \"taskPromptFile\": \"<path>\" }].");
                }
            }

            // Gate check validation
            if (state.GateCheck is not null)
            {
                if (!config.Roles.ContainsKey(state.GateCheck.Role))
                    errors.Add($"State '{stateId}' ({state.Name}) gateCheck references role '{state.GateCheck.Role}' which does not exist in Roles.");

                if (string.IsNullOrWhiteSpace(state.GateCheck.TaskPromptFile) && string.IsNullOrWhiteSpace(state.GateCheck.TaskPrompt))
                    errors.Add($"State '{stateId}' ({state.Name}) gateCheck has no taskPromptFile or taskPrompt.");
            }

            // Optional steps validation
            if (state.OptionalSteps is { Count: > 0 })
            {
                if (state.GateCheck is null)
                    errors.Add($"State '{stateId}' ({state.Name}) has optionalSteps but no gateCheck. Optional steps can only be requested by a gate check.");

                var optionalNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var optStep in state.OptionalSteps)
                {
                    if (string.IsNullOrWhiteSpace(optStep.Name))
                    {
                        errors.Add($"State '{stateId}' ({state.Name}) has an optional step with an empty name.");
                        continue;
                    }

                    if (!optionalNames.Add(optStep.Name))
                        errors.Add($"State '{stateId}' ({state.Name}) has duplicate optional step name '{optStep.Name}'.");

                    if (globalOptionalNames.TryGetValue(optStep.Name, out var otherState))
                    {
                        if (!string.Equals(otherState, stateId, StringComparison.OrdinalIgnoreCase))
                            errors.Add($"Optional step name '{optStep.Name}' is defined in both state '{otherState}' and state '{stateId}'. Names must be unique across the whole config.");
                    }
                    else
                    {
                        globalOptionalNames[optStep.Name] = stateId;
                    }

                    if (string.IsNullOrWhiteSpace(optStep.Role))
                        errors.Add($"State '{stateId}' ({state.Name}) optional step '{optStep.Name}' has no role.");
                    else if (!config.Roles.ContainsKey(optStep.Role))
                        errors.Add($"State '{stateId}' ({state.Name}) optional step '{optStep.Name}' references role '{optStep.Role}' which does not exist in Roles.");

                    if (string.IsNullOrWhiteSpace(optStep.TaskPrompt) && string.IsNullOrWhiteSpace(optStep.TaskPromptFile))
                        errors.Add($"State '{stateId}' ({state.Name}) optional step '{optStep.Name}' has neither taskPrompt nor taskPromptFile.");

                    if (state.Steps?.Any(s => string.Equals(s.Name, optStep.Name, StringComparison.OrdinalIgnoreCase)) == true)
                        errors.Add($"State '{stateId}' ({state.Name}) optional step '{optStep.Name}' collides with a mandatory step name.");
                }
            }

            // Validate transition targets and actions
            foreach (var (outcome, target) in state.Transitions)
            {
                // Validate moveToColumn targets reference valid effective column names
                if (target.Column is string col
                    && !config.States.Keys.Any(k =>
                        string.Equals(config.GetEffectiveColumn(k), col, StringComparison.OrdinalIgnoreCase)))
                {
                    errors.Add($"State '{stateId}' ({state.Name}) transition '{outcome}' targets column '{col}' which is not mapped to any state.");
                }

                // Validate action types and required fields
                foreach (var action in target.Actions)
                {
                    if (action.Type is not (ActionTypes.MoveToColumn or ActionTypes.AddLabel or ActionTypes.RemoveLabel
                        or ActionTypes.Assign or ActionTypes.Unassign or ActionTypes.SetField or ActionTypes.ClearField
                        or ActionTypes.UpdateParentSum or ActionTypes.CompleteParentIfReady))
                    {
                        errors.Add($"State '{stateId}' ({state.Name}) transition '{outcome}' has unknown action type '{action.Type}'.");
                    }

                    if (action.Type is ActionTypes.MoveToColumn or ActionTypes.AddLabel or ActionTypes.RemoveLabel
                        or ActionTypes.Assign or ActionTypes.SetField
                        && string.IsNullOrEmpty(action.Value))
                    {
                        errors.Add($"State '{stateId}' ({state.Name}) transition '{outcome}' action '{action.Type}' requires a value.");
                    }

                    if (action.Type is ActionTypes.SetField or ActionTypes.ClearField or ActionTypes.UpdateParentSum
                        && string.IsNullOrEmpty(action.Field))
                    {
                        errors.Add($"State '{stateId}' ({state.Name}) transition '{outcome}' action '{action.Type}' requires a field name.");
                    }
                }
            }

            // Validate filters
            if (state.Filters is { Count: > 0 })
            {
                foreach (var filter in state.Filters)
                {
                    if (filter.Type is not (FilterTypes.Label or FilterTypes.Assignee or FilterTypes.Field))
                        errors.Add($"State '{stateId}' ({state.Name}) filter has unknown type '{filter.Type}'.");

                    var validOps = filter.Type switch
                    {
                        FilterTypes.Label    => new[] { FilterOperators.Exists, FilterOperators.NotExists },
                        FilterTypes.Assignee => new[] { FilterOperators.IsEmpty, FilterOperators.IsNotEmpty,
                                                        FilterOperators.Equals, FilterOperators.NotEquals },
                        FilterTypes.Field    => new[] { FilterOperators.Equals, FilterOperators.NotEquals,
                                                        FilterOperators.IsEmpty, FilterOperators.IsNotEmpty },
                        _                    => Array.Empty<string>()
                    };
                    if (!validOps.Contains(filter.Operator))
                        errors.Add($"State '{stateId}' ({state.Name}) filter operator '{filter.Operator}' is not valid for type '{filter.Type}'.");

                    if (filter.Type == FilterTypes.Label && string.IsNullOrEmpty(filter.Value))
                        errors.Add($"State '{stateId}' ({state.Name}) label filter requires a value.");

                    if (filter.Operator is FilterOperators.Equals or FilterOperators.NotEquals
                        && string.IsNullOrEmpty(filter.Value))
                        errors.Add($"State '{stateId}' ({state.Name}) filter with operator '{filter.Operator}' requires a value.");

                    if (filter.Type == FilterTypes.Field && string.IsNullOrEmpty(filter.Field))
                        errors.Add($"State '{stateId}' ({state.Name}) field filter requires a 'field' property.");
                }
            }

            // ── children_complete state validation ───────────────────────────
            if (string.Equals(state.GateType, GateTypes.ChildrenComplete, StringComparison.OrdinalIgnoreCase))
            {
                if (!state.Transitions.ContainsKey(TransitionKeys.Complete))
                    errors.Add($"State '{stateId}' ({state.Name}) is children_complete but has no 'COMPLETE' transition.");
            }

            // ── candidate / evaluator / slots validation ─────────────────────
            if (state.Steps is { Count: > 0 })
            {
                foreach (var step in state.Steps)
                {
                    ValidateStepSlots(stateId, state, step, config, errors);
                }
            }

            // ── generationConfig validation ──────────────────────────────────
            if (state.Steps is { Count: > 0 })
            {
                foreach (var step in state.Steps)
                {
                    if (step.GenerationConfig is not { } genCfg) continue;

                    if (string.IsNullOrWhiteSpace(genCfg.TargetType))
                    {
                        errors.Add($"State '{stateId}' ({state.Name}) step '{step.Name}' generationConfig has empty targetType.");
                        continue;
                    }

                    // targetType must exist in cardTypes (if cardTypes is defined)
                    if (config.CardTypes is not null
                        && !config.CardTypes.ContainsKey(genCfg.TargetType))
                    {
                        errors.Add($"State '{stateId}' ({state.Name}) step '{step.Name}' generationConfig.targetType '{genCfg.TargetType}' is not defined in cardTypes.");
                    }

                    // targetColumn (if specified) must reference a known effective column name
                    if (genCfg.TargetColumn is not null
                        && !config.States.Keys.Any(k =>
                            string.Equals(config.GetEffectiveColumn(k), genCfg.TargetColumn, StringComparison.OrdinalIgnoreCase)))
                    {
                        errors.Add($"State '{stateId}' ({state.Name}) step '{step.Name}' generationConfig.targetColumn '{genCfg.TargetColumn}' is not a known column.");
                    }

                    // setFields: keys non-empty, values non-empty
                    if (genCfg.SetFields is { Count: > 0 })
                    {
                        foreach (var (k, v) in genCfg.SetFields)
                        {
                            if (string.IsNullOrWhiteSpace(k))
                                errors.Add($"State '{stateId}' ({state.Name}) step '{step.Name}' generationConfig.setFields has an empty field name.");
                            if (string.IsNullOrWhiteSpace(v))
                                errors.Add($"State '{stateId}' ({state.Name}) step '{step.Name}' generationConfig.setFields['{k}'] has an empty value.");
                        }
                    }
                }
            }
        }

        // ── cardTypes allowedChildren cross-check ────────────────────────────
        if (config.CardTypes is not null)
        {
            foreach (var (typeName, typeDef) in config.CardTypes)
            {
                if (typeDef.AllowedChildren is not { Count: > 0 }) continue;

                foreach (var childType in typeDef.AllowedChildren)
                {
                    if (!config.CardTypes.ContainsKey(childType))
                        errors.Add($"cardTypes['{typeName}'].allowedChildren contains '{childType}' which is not a defined card type.");
                }
            }
        }

        // Note: Sections can be empty for roles that don't write to card body
        // (e.g., gate_checker, code_reviewer — they produce comments only)

        // ── Shared-column filter enforcement ────────────────────────────────────
        // When multiple states share the same effective column, all states sharing that column
        // must have filters if any of them is actionable (agent_run, system_merge, children_complete).
        var statesByColumn = config.States
            .GroupBy(kvp => config.GetEffectiveColumn(kvp.Key), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .ToList();

        foreach (var group in statesByColumn)
        {
            var hasActionable = group.Any(kvp =>
                string.Equals(kvp.Value.GateType, GateTypes.AgentRun, StringComparison.OrdinalIgnoreCase)
                || string.Equals(kvp.Value.GateType, GateTypes.SystemMerge, StringComparison.OrdinalIgnoreCase)
                || string.Equals(kvp.Value.GateType, GateTypes.ChildrenComplete, StringComparison.OrdinalIgnoreCase));

            if (!hasActionable) continue;

            foreach (var (sid, st) in group)
            {
                if (st.Filters is null or { Count: 0 })
                    errors.Add($"State '{sid}' ({st.Name}) shares column '{group.Key}' with another actionable state but has no filters. Add filters to disambiguate.");
            }
        }

        // ── Estimation config sanity ─────────────────────────────────────────
        if (config.Estimation is { } est)
        {
            if (est.Scale is { Count: > 0 })
            {
                if (est.Scale.Any(v => v <= 0))
                    errors.Add("estimation.scale contains non-positive values.");

                for (var i = 1; i < est.Scale.Count; i++)
                {
                    if (est.Scale[i] <= est.Scale[i - 1])
                    {
                        errors.Add("estimation.scale must be strictly monotonic increasing.");
                        break;
                    }
                }

                if (!est.Scale.Contains(est.CalibrationSize))
                    errors.Add($"estimation.calibrationSize ({est.CalibrationSize}) is not present in estimation.scale.");
            }
            else if (est.Scale is not null)
            {
                errors.Add("estimation.scale is present but empty.");
            }
        }

        // ── card types are typed data (B5): keys must be valid card_type values ──
        if (config.CardTypes is not null)
        {
            foreach (var typeName in config.CardTypes.Keys)
            {
                try { CardFields.ParseType(typeName); }
                catch (ArgumentException ex)
                {
                    errors.Add($"cardTypes key '{typeName}' is not a valid card type: {ex.Message}");
                }
                if (!string.Equals(typeName, typeName.ToLowerInvariant(), StringComparison.Ordinal))
                    errors.Add($"cardTypes key '{typeName}' must be lower-case.");
            }
        }

        ValidateSections(config, errors);
        ValidateUntrustedSteps(config, errors);
        ValidateReadsUntrusted(config, errors);
        ValidateToolRoles(config, errors);
        foreach (var (stateKey, st) in config.States)
            errors.AddRange(TaskBoard.Board.Capabilities.Requirements.Validate(st.Requires, $"State '{stateKey}' requires"));
        ValidateTypedLiterals(config, errors);

        if (config.DependencyPolicy is { } dep)
        {
            if (dep.EnforcedStates is { Count: > 0 })
            {
                foreach (var stateName in dep.EnforcedStates)
                {
                    if (!config.States.Any(kvp =>
                            string.Equals(kvp.Value.Name, stateName, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(config.GetEffectiveColumn(kvp.Key), stateName, StringComparison.OrdinalIgnoreCase)))
                    {
                        errors.Add($"dependencyPolicy.enforcedStates contains '{stateName}' which is not a workflow state name or effective column.");
                    }
                }
            }

            if (dep.SatisfiedColumns is { Count: > 0 })
            {
                // Accept either a workflow state name or an effective column —
                // symmetric with the enforcedStates check above. The runtime
                // ultimately compares against the blocker's column on the board,
                // so a state-name entry only "works" when its effective column
                // equals the state name (the common 1:1 case).
                foreach (var column in dep.SatisfiedColumns)
                {
                    if (!config.States.Any(kvp =>
                            string.Equals(kvp.Value.Name, column, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(config.GetEffectiveColumn(kvp.Key), column, StringComparison.OrdinalIgnoreCase)))
                    {
                        errors.Add($"dependencyPolicy.satisfiedColumns contains '{column}' which is not a known workflow state name or effective column.");
                    }
                }
            }
        }

        if (validatePolling)
            ValidatePollingConfig(config, errors);

        ValidateRerunConfig(config, errors);

        return errors;
    }

    /// <summary>
    /// Hard errors only — bad values that would silently fall through at runtime.
    /// Soft warnings are emitted via <see cref="Audit"/>.
    /// </summary>
    private static void ValidateRerunConfig(WorkflowConfig config, List<string> errors)
    {
        if (config.Rerun is not { } rerun) return;

        // defaultBranch: null = auto-detect; empty/whitespace string = misconfigured.
        if (rerun.DefaultBranch is not null && string.IsNullOrWhiteSpace(rerun.DefaultBranch))
        {
            errors.Add("rerun.defaultBranch is set to an empty/whitespace string. Use null to auto-detect via 'git symbolic-ref --short refs/remotes/origin/HEAD', or set a non-empty branch name.");
        }

        // diff.summaryThresholdBytes: must be a positive byte count when set.
        // The runtime divides on this value, and a non-positive threshold would
        // make the summary-mode branch fire on every diff (or never).
        if (rerun.Diff is { SummaryThresholdBytes: { } threshold } && threshold <= 0)
        {
            errors.Add($"rerun.diff.summaryThresholdBytes must be a positive byte count; got {threshold}. Defaults to 51200 (50 KB) when omitted.");
        }
    }

    /// <summary>
    /// Per-step validation of candidate / evaluator / slots. Walks both the
    /// legacy step-level <c>Candidates+Evaluator</c> and the new <c>Slots</c>
    /// list via <see cref="WorkflowStep.GetEffectiveSlots"/> so the rules are
    /// uniform across both shapes.
    /// </summary>
    /// <remarks>
    /// Mixing the legacy and new shape (setting both <c>Candidates</c> and
    /// <c>Slots</c> on the same step) is rejected up front — the runtime would
    /// silently prefer one and the user would not notice. Likewise an evaluator
    /// without candidates remains an error.
    /// </remarks>
    private static void ValidateStepSlots(
        string stateId, WorkflowState state, WorkflowStep step,
        WorkflowConfig config, List<string> errors)
    {
        var hasLegacyCandidates = step.Candidates is { Count: > 0 };
        var hasLegacyEvaluator = step.Evaluator is not null;
        var hasSlots = step.Slots is { Count: > 0 };

        // ── shape: legacy vs new ────────────────────────────────────────────
        if (hasSlots && (hasLegacyCandidates || hasLegacyEvaluator))
            errors.Add($"State '{stateId}' ({state.Name}) step '{step.Name}' sets BOTH 'slots' and the legacy 'candidates'/'evaluator' fields. Use one form: either 'candidates'+'evaluator' (single slot) OR 'slots' (ordered fallback chain).");

        if (!hasLegacyCandidates && hasLegacyEvaluator)
            errors.Add($"State '{stateId}' ({state.Name}) step '{step.Name}' has an evaluator but no candidates. Remove the evaluator or add at least one candidate.");

        // ── per-slot validation (uniform across legacy + new) ───────────────
        var slots = step.GetEffectiveSlots();
        for (var slotIdx = 0; slotIdx < slots.Count; slotIdx++)
        {
            var slot = slots[slotIdx];
            var slotLabel = slots.Count == 1 && !hasSlots
                ? $"step '{step.Name}'"
                : $"step '{step.Name}' slot {slotIdx}";

            if (slot.Candidates is null or { Count: 0 })
            {
                errors.Add($"State '{stateId}' ({state.Name}) {slotLabel} has no candidates. Every slot must have at least one candidate.");
                continue;
            }

            // 2+ candidates require an evaluator (single-candidate slots may
            // omit it — the runtime surfaces the candidate's result directly).
            if (slot.Candidates.Count >= 2 && slot.Evaluator is null)
                errors.Add($"State '{stateId}' ({state.Name}) {slotLabel} has {slot.Candidates.Count} candidates but no evaluator. Multi-candidate slots need an evaluator to pick the winner.");

            // Per-candidate field checks
            for (var ci = 0; ci < slot.Candidates.Count; ci++)
            {
                var cand = slot.Candidates[ci];
                if (string.IsNullOrWhiteSpace(cand.Provider))
                    errors.Add($"State '{stateId}' ({state.Name}) {slotLabel} candidate #{ci} has an empty provider.");

                if (cand.Retries < 0)
                    errors.Add($"State '{stateId}' ({state.Name}) {slotLabel} candidate #{ci} has negative retries={cand.Retries}. Retries must be 0 or greater.");
            }

            // Evaluator validation (when set)
            if (slot.Evaluator is { } ev)
            {
                if (string.IsNullOrWhiteSpace(ev.Role))
                    errors.Add($"State '{stateId}' ({state.Name}) {slotLabel} evaluator has no role.");
                else if (!config.Roles.ContainsKey(ev.Role))
                    errors.Add($"State '{stateId}' ({state.Name}) {slotLabel} evaluator references role '{ev.Role}' which does not exist in Roles.");

                if (string.IsNullOrWhiteSpace(ev.TaskPrompt) && string.IsNullOrWhiteSpace(ev.TaskPromptFile))
                    errors.Add($"State '{stateId}' ({state.Name}) {slotLabel} evaluator has neither taskPrompt nor taskPromptFile.");
            }
        }
    }

    /// <summary>
    /// Non-fatal audit checks — return soft warnings about configurations that are
    /// valid but might not be what the operator intended. Callers log these as
    /// warnings; they do not block startup.
    /// </summary>
    public static List<string> Audit(WorkflowConfig config, IReadOnlyDictionary<string, int>? resourceCapacityByProvider = null)
    {
        var warnings = new List<string>();
        AuditCrossProviderCandidateModels(config, warnings);
        AuditFinalSlotRetries(config, warnings);
        AuditExplicitReads(config, warnings);
        AuditQuota(config, warnings);
        if (resourceCapacityByProvider is not null) AuditResourceFanOut(config, resourceCapacityByProvider, warnings);
        return warnings;
    }

    /// <summary>
    /// P4-4 (H1): a slot with more candidates on one login (or the one local model) than its configured capacity still runs, but the
    /// extra candidates wait for a sibling to finish. A note, so the cost in wall time is a choice and not a surprise.
    /// </summary>
    private static void AuditResourceFanOut(WorkflowConfig config, IReadOnlyDictionary<string, int> capacityByProvider, List<string> warnings)
    {
        foreach (var (stateId, state) in config.States)
            foreach (var step in state.Steps ?? [])
            {
                var slots = step.GetEffectiveSlots();
                for (var i = 0; i < slots.Count; i++)
                {
                    if (slots[i].Candidates is not { Count: > 1 } candidates) continue;
                    // Providers that share one resource count together: both Claude keys are the same login.
                    foreach (var group in candidates
                                 .Where(c => capacityByProvider.ContainsKey(c.Provider))
                                 .GroupBy(c => c.Provider.Contains("qwen", StringComparison.OrdinalIgnoreCase) ? "local model"
                                     : c.Provider.Contains("codex", StringComparison.OrdinalIgnoreCase) ? "Codex" : "Claude"))
                    {
                        var capacity = capacityByProvider[group.First().Provider];
                        if (group.Count() > capacity)
                            warnings.Add($"State '{stateId}' step '{step.Name}' slot {i}: {group.Count()} {group.Key} candidates, capacity {capacity}: " +
                                         $"the extra {(group.Count() - capacity == 1 ? "one waits" : "ones wait")} for a sibling to finish.");
                    }
                }
            }
    }

    /// <summary>
    /// An explicit <c>reads</c> replaces the implicit "earlier steps of this state" dependency. Warns when a step lists
    /// <c>reads</c> but leaves out an earlier same-state writer, so that is a choice and not an accident.
    /// </summary>
    private static void AuditExplicitReads(WorkflowConfig config, List<string> warnings)
    {
        foreach (var (stateId, state) in config.States)
        {
            var steps = state.Steps ?? [];
            for (var i = 0; i < steps.Count; i++)
            {
                if (steps[i].Reads is not { } reads) continue;
                for (var j = 0; j < i; j++)
                {
                    var key = steps[j].SectionKey;
                    if (key is not null && !reads.Contains(key) && key != steps[i].SectionKey)
                        warnings.Add($"State '{stateId}' step '{steps[i].Name}' declares reads but omits '{key}' (written by earlier step '{steps[j].Name}'). The step neither sees nor hashes it.");
                }
            }
        }
    }

    /// <summary>
    /// Warns when a step's final fallback slot has all candidates with zero
    /// retries. A transient outage of that slot's provider(s) (rate limit,
    /// timeout) will surface as a step-level error rather than being absorbed
    /// by retry. The point of fallbacks is graceful degradation; if every slot
    /// is "expensive subscription, no retries" the operator gets paged on
    /// every blip. Worth flagging on review even though the config is valid.
    /// </summary>
    private static void AuditFinalSlotRetries(WorkflowConfig config, List<string> warnings)
    {
        foreach (var (stateId, state) in config.States)
        {
            if (state.Steps is not { Count: > 0 }) continue;

            foreach (var step in state.Steps)
            {
                var slots = step.GetEffectiveSlots();
                if (slots.Count == 0) continue;

                var lastSlot = slots[^1];
                if (lastSlot.Candidates is null or { Count: 0 }) continue;
                if (lastSlot.Candidates.All(c => c.Retries == 0))
                {
                    var slotsCount = slots.Count;
                    var location = slotsCount > 1
                        ? $"step '{step.Name}' final slot (index {slotsCount - 1})"
                        : $"step '{step.Name}' (single slot)";
                    warnings.Add(
                        $"State '{stateId}' ({state.Name}) {location} has all candidates with 0 retries. " +
                        "A transient outage (rate limit, timeout) of this slot's provider(s) will surface " +
                        "as a step-level error with no graceful degradation. Add 'retries' to at least one " +
                        "candidate, or add a cheaper fallback slot, to make this step outage-tolerant.");
                }
            }
        }
    }

    /// <summary>
    /// Warns when a candidate's <c>provider</c> differs from its step role's
    /// configured provider AND the candidate doesn't pin a <c>model</c>.
    /// In that case the runtime will deliberately NOT pass the role's default
    /// model to the candidate's executor — the role default is provider-scoped
    /// and would be nonsense for a different provider (e.g. Codex CLI rejects
    /// <c>--model claude-opus-4-6</c> with "model not supported when using
    /// Codex with a ChatGPT account"). The candidate's executor will fall back
    /// to its own default model, which may not be what the operator wanted.
    /// Pin a model on the candidate to silence this warning.
    /// </summary>
    private static void AuditCrossProviderCandidateModels(WorkflowConfig config, List<string> warnings)
    {
        foreach (var (stateId, state) in config.States)
        {
            if (state.Steps is not { Count: > 0 }) continue;

            foreach (var step in state.Steps)
            {
                if (!config.Roles.TryGetValue(step.Role, out var role)) continue;

                var slots = step.GetEffectiveSlots();
                if (slots.Count == 0) continue;

                for (var slotIdx = 0; slotIdx < slots.Count; slotIdx++)
                {
                    var slot = slots[slotIdx];
                    if (slot.Candidates is null or { Count: 0 }) continue;

                    var slotLabel = slots.Count == 1
                        ? $"step '{step.Name}'"
                        : $"step '{step.Name}' slot {slotIdx}";

                    for (var i = 0; i < slot.Candidates.Count; i++)
                    {
                        var candidate = slot.Candidates[i];
                        if (string.IsNullOrEmpty(candidate.Provider)) continue;
                        if (string.Equals(candidate.Provider, role.Provider, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!string.IsNullOrWhiteSpace(candidate.Model)) continue;

                        warnings.Add(
                            $"State '{stateId}' ({state.Name}) {slotLabel} candidate #{i} uses provider " +
                            $"'{candidate.Provider}' on role '{step.Role}' (role.provider='{role.Provider}', " +
                            $"role.model='{role.Model}'). The role's default model will NOT be passed to the " +
                            $"candidate's executor (it would mis-route across providers — e.g. a Claude model name " +
                            $"on a Codex executor). The candidate's executor will use its own default. " +
                            $"Set 'model' on the candidate to pin a specific model for this provider.");
                    }
                }
            }
        }
    }

    private static bool HasAnyKey(IReadOnlyDictionary<string, string>? dict, IEnumerable<string> keys)
    {
        if (dict is null) return false;
        foreach (var k in keys)
            if (dict.ContainsKey(k)) return true;
        return false;
    }

    private static void ValidatePollingConfig(WorkflowConfig config, List<string> errors)
    {
        var runnableStates = config.States
            .Where(kvp => kvp.Value.GateType is GateTypes.AgentRun or GateTypes.SystemMerge or GateTypes.ChildrenComplete or GateTypes.StepLoop)
            .ToList();

        foreach (var (stateId, state) in runnableStates)
        {
            if (state.PipelineOrder <= 0)
                errors.Add($"State '{stateId}' ({state.Name}) is {state.GateType} but has no pipelineOrder (must be > 0 for polling mode).");
        }

        var duplicateOrders = runnableStates
            .Where(kvp => kvp.Value.PipelineOrder > 0)
            .GroupBy(kvp => kvp.Value.PipelineOrder)
            .Where(g => g.Count() > 1)
            .ToList();

        foreach (var group in duplicateOrders)
        {
            var names = string.Join(", ", group.Select(kvp => $"'{kvp.Key}'"));
            errors.Add($"Duplicate pipelineOrder {group.Key} on runnable states: {names}.");
        }

        if (config.Polling is not null)
        {
            if (config.Polling.PriorityOrder is not null)
            {
                foreach (var p in config.Polling.PriorityOrder)
                {
                    if (!PriorityLiteral.IsMatch(p ?? ""))
                        errors.Add($"polling.priorityOrder entry '{p}' is not a priority (P0 to P9).");
                }

                var duplicateValues = config.Polling.PriorityOrder
                    .GroupBy(v => v, StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Count() > 1)
                    .Select(g => g.Key)
                    .ToList();

                if (duplicateValues.Count > 0)
                    errors.Add($"polling.priorityOrder contains duplicate values: {string.Join(", ", duplicateValues)}.");
            }
        }
    }
}

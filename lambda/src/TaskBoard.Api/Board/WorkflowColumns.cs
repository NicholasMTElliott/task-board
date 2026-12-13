using System.Text.Json;

namespace TaskBoard.Api.Board;

/// <summary>
/// <c>ReviewSections</c>: keys of the untrusted sections whose step sends its COMPLETE here (the owner reads them in this column).
/// Derived from the workflow, never named in the UI.
/// </summary>
public sealed record WorkflowColumn(string Name, string GateType, int PipelineOrder, IReadOnlyList<string>? ReviewSections = null);

/// <summary>A step of a workflow state. <c>Section</c> is the explicit <c>section</c> key, if the file sets one.</summary>
public sealed record WorkflowStepInfo(string Name, string? Section, bool ProducesContract, bool Untrusted = false);

/// <summary>
/// One workflow state as the API needs it to explain a decision. <c>Name</c> is the state's <c>name</c> (what the worker writes
/// to <c>card_event.state_name</c>), <c>Key</c> its dictionary key. <c>Transitions</c> maps an outcome (case-insensitive) to the
/// column it moves the card to (an array form uses its first <c>moveToColumn</c>).
/// </summary>
public sealed record WorkflowStateInfo(string Key, string Name, string Column, string GateType,
    IReadOnlyList<WorkflowStepInfo> Steps, IReadOnlyDictionary<string, string> Transitions,
    TaskBoard.Board.Quota.QuotaStateSpec? Quota = null,
    // P4-2: what a worker needs to run a card here (the worker's CapabilitySpecs.For, from the JSON), and the quota spec rebuilt
    // without the fallbacks a given worker set cannot run (H3).
    IReadOnlyList<TaskBoard.Board.Capabilities.Requirement>? Needs = null,
    TaskBoard.Board.Capabilities.CapabilityStateSpec? NeedSpec = null,
    Func<Func<string?, IReadOnlyList<string>, bool>, TaskBoard.Board.Quota.QuotaStateSpec>? QuotaFor = null,
    // P4-4: the providers the first executor call of the state may run on (the worker's ResourceSpecs.FirstCall, from the JSON), and
    // the role of that call when it is one plain role (the one quota may move to a fallback), else null.
    IReadOnlyList<string?>? FirstCall = null, string? FirstRole = null);

/// <summary>The worker's <c>dependencyPolicy</c> (the parts the board shows). See <c>DependencyGuard</c>.</summary>
public sealed record DependencyPolicyInfo(bool Enabled, IReadOnlyList<string> EnforcedStates, IReadOnlyList<string> SatisfiedColumns);

/// <summary>
/// Board columns from the worker's workflow file (<c>WorkflowConfigPath</c>), in declaration order.
/// Reads only what the API needs (<c>states.*.{name,column,gateType,pipelineOrder,steps,transitions}</c>, <c>cardTypes</c>);
/// the worker owns full validation.
/// Several states may share a column (filters); the first state's gate type is reported.
/// </summary>
public sealed class WorkflowColumns
{
    public IReadOnlyList<WorkflowColumn> Columns { get; }

    /// <summary>Column of the <c>step_loop</c> state (where the worker runs the next step), if any.</summary>
    public string? StepLoopColumn { get; }

    /// <summary>Column of the agent_run state whose step has <c>producesContract: true</c>, if any.</summary>
    public string? ContractColumn { get; }

    /// <summary>Keys of <c>cardTypes</c> (lower-cased). Empty when the workflow declares none, which means any type key is accepted.</summary>
    public IReadOnlyList<string> CardTypes { get; }

    /// <summary>Every state, in declaration order.</summary>
    public IReadOnlyList<WorkflowStateInfo> States { get; }

    /// <summary>Columns whose state is <c>terminal</c> (as the worker's <c>GetTerminalColumnNames</c>).</summary>
    public IReadOnlySet<string> TerminalColumns { get; }

    /// <summary>Columns whose state is <c>manual_entry</c> (the backlog).</summary>
    public IReadOnlySet<string> ManualEntryColumns { get; }

    /// <summary>
    /// Section keys of steps marked <c>untrusted</c> (explicit <c>section</c>, else the step name). The API also reads the
    /// flag from each section row, so a renamed workflow can't hide stored untrusted text.
    /// </summary>
    public IReadOnlySet<string> UntrustedSectionKeys { get; }

    /// <summary>The workflow's <c>dependencyPolicy</c>; null when it declares none (nothing is enforced).</summary>
    public DependencyPolicyInfo? DependencyPolicy { get; }

    /// <summary>
    /// Columns in which a blocker counts as done: the policy's <c>satisfiedColumns</c>, or the terminal columns when it lists
    /// none (the worker's <c>DependencyGuard</c> rule). Case-insensitive.
    /// </summary>
    public IReadOnlySet<string> SatisfiedColumns { get; }

    /// <summary>The worker refuses a blocked card only when the policy is enabled AND names at least one enforced state.</summary>
    public bool DependenciesEnforced => DependencyPolicy is { Enabled: true, EnforcedStates.Count: > 0 };

    /// <summary>
    /// Columns where an unsatisfied blocker holds a card, when enforced. An <c>enforcedStates</c> entry matches a state's
    /// <c>name</c> or a column name (case-insensitive), as the worker does.
    /// </summary>
    public IReadOnlyList<string> DependencyHoldsAt { get; }

    public WorkflowColumns(IReadOnlyList<WorkflowColumn> columns, string? stepLoopColumn = null, string? contractColumn = null,
        IReadOnlyList<string>? cardTypes = null, IReadOnlyList<WorkflowStateInfo>? states = null,
        DependencyPolicyInfo? dependencyPolicy = null)
    {
        Columns = columns;
        StepLoopColumn = stepLoopColumn;
        ContractColumn = contractColumn;
        CardTypes = cardTypes ?? [];
        States = states ?? [];
        TerminalColumns = States.Where(s => s.GateType == "terminal").Select(s => s.Column).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ManualEntryColumns = States.Where(s => s.GateType == "manual_entry").Select(s => s.Column).ToHashSet(StringComparer.OrdinalIgnoreCase);
        UntrustedSectionKeys = States.SelectMany(s => s.Steps).Where(x => x.Untrusted).Select(x => x.Section ?? x.Name)
            .ToHashSet(StringComparer.Ordinal);
        DependencyPolicy = dependencyPolicy;
        SatisfiedColumns = dependencyPolicy is { SatisfiedColumns.Count: > 0 }
            ? dependencyPolicy.SatisfiedColumns.ToHashSet(StringComparer.OrdinalIgnoreCase)
            : TerminalColumns;
        DependencyHoldsAt = !DependenciesEnforced
            ? []
            : columns.Select(c => c.Name).Where(col =>
                dependencyPolicy!.EnforcedStates.Any(e => string.Equals(e, col, StringComparison.OrdinalIgnoreCase))
                || States.Any(s => string.Equals(s.Column, col, StringComparison.OrdinalIgnoreCase)
                    && dependencyPolicy.EnforcedStates.Any(e => string.Equals(e, s.Name, StringComparison.OrdinalIgnoreCase)))).ToList();
    }

    public bool Contains(string? column) =>
        column is not null && Columns.Any(c => string.Equals(c.Name, column, StringComparison.Ordinal));

    /// <summary>Loads the workflow file; relative paths resolve against the content root. Missing file = startup error.</summary>
    public static WorkflowColumns Load(string? path, string contentRoot, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new InvalidOperationException("WorkflowConfigPath is required.");
        path = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(contentRoot, path));
        if (!File.Exists(path))
            throw new InvalidOperationException($"WorkflowConfigPath '{path}' does not exist.");

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var columns = new List<WorkflowColumn>();
        var states = new List<WorkflowStateInfo>();
        string? stepLoop = null, contract = null;
        var roles = QuotaRoles(doc.RootElement);
        var mergeRole = doc.RootElement.TryGetProperty("mergeResolution", out var mr) && mr.ValueKind == JsonValueKind.Object
            && mr.TryGetProperty("role", out var mrr) && mrr.ValueKind == JsonValueKind.String ? mrr.GetString() : null;
        foreach (var state in doc.RootElement.GetProperty("states").EnumerateObject())
        {
            var s = state.Value;
            var name = s.TryGetProperty("column", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : state.Name;
            var gate = s.TryGetProperty("gateType", out var g) ? g.GetString() ?? "" : "";
            // Same rule as the worker's validator (case-insensitive): working columns are gone.
            if (string.Equals(gate, "in_progress", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"State '{state.Name}' has gateType 'in_progress'. Working columns were removed; delete this state.");
            if (s.TryGetProperty("transitions", out var tr) && tr.ValueKind == JsonValueKind.Object &&
                tr.EnumerateObject().Any(t => string.Equals(t.Name, "IN_PROGRESS", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(
                    $"State '{state.Name}' has an IN_PROGRESS transition. A card now stays in its column while a worker runs it; remove the IN_PROGRESS transition.");
            if (gate == "step_loop") stepLoop ??= name;
            var stepInfos = new List<WorkflowStepInfo>();
            if (s.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
            {
                foreach (var st in steps.EnumerateArray())
                {
                    var produces = st.TryGetProperty("producesContract", out var pc) && pc.ValueKind == JsonValueKind.True;
                    stepInfos.Add(new WorkflowStepInfo(
                        st.TryGetProperty("name", out var sn) && sn.ValueKind == JsonValueKind.String ? sn.GetString()! : "",
                        st.TryGetProperty("section", out var sec) && sec.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sec.GetString())
                            ? sec.GetString() : null,
                        produces,
                        st.TryGetProperty("untrusted", out var ut) && ut.ValueKind == JsonValueKind.True));
                }
                if (stepInfos.Any(x => x.ProducesContract)) contract ??= name;
            }
            var transitions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (s.TryGetProperty("transitions", out var trs) && trs.ValueKind == JsonValueKind.Object)
                foreach (var t in trs.EnumerateObject())
                    if (MoveTarget(t.Value) is { } target) transitions[t.Name] = target;
            var stateName = s.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nm.GetString())
                ? nm.GetString()! : state.Name;
            // The rebuild closure outlives the JsonDocument: it works on a detached copy of the state.
            var detached = s.Clone();
            states.Add(new WorkflowStateInfo(state.Name, stateName, name, gate, stepInfos, transitions,
                QuotaSpec(stateName, gate, s, roles, mergeRole), NeedSpec(gate, s, roles).Compose(), NeedSpec(gate, s, roles),
                canRun => QuotaSpec(stateName, gate, detached, roles, mergeRole, canRun), FirstCall(gate, s, roles), FirstRole(gate, s)));
            if (columns.Any(x => x.Name == name)) continue;
            var order = s.TryGetProperty("pipelineOrder", out var o) && o.TryGetInt32(out var oi) ? oi : 0;
            columns.Add(new WorkflowColumn(name, gate, order));
        }
        if (columns.Count == 0) throw new InvalidOperationException($"Workflow '{path}' defines no states.");
        logger.LogInformation("Loaded {Count} board columns from {Path}", columns.Count, path);
        var types = doc.RootElement.TryGetProperty("cardTypes", out var ct) && ct.ValueKind == JsonValueKind.Object
            ? ct.EnumerateObject().Select(t => t.Name.ToLowerInvariant()).ToList()
            : [];
        DependencyPolicyInfo? policy = null;
        if (doc.RootElement.TryGetProperty("dependencyPolicy", out var dp) && dp.ValueKind == JsonValueKind.Object)
        {
            static List<string> Strings(JsonElement parent, string name) =>
                parent.TryGetProperty(name, out var arr) && arr.ValueKind == JsonValueKind.Array
                    ? arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                    : [];
            policy = new DependencyPolicyInfo(
                dp.TryGetProperty("enabled", out var en) && en.ValueKind == JsonValueKind.True,
                Strings(dp, "enforcedStates"), Strings(dp, "satisfiedColumns"));
        }
        // The column an untrusted step's COMPLETE goes to is where the owner reads what it wrote.
        var review = states.Where(st => st.Transitions.ContainsKey("COMPLETE"))
            .SelectMany(st => st.Steps.Where(x => x.Untrusted).Select(x => (Column: st.Transitions["COMPLETE"], Key: x.Section ?? x.Name))).ToList();
        var shown = columns.Select(col => col with
        {
            ReviewSections = review.Where(r => string.Equals(r.Column, col.Name, StringComparison.Ordinal)).Select(r => r.Key).Distinct().ToList(),
        }).ToList();
        return new WorkflowColumns(shown, stepLoop, contract, types, states, policy);
    }

    // ── Quota (P4-3): the roles of a state, as the worker's QuotaSpecs.For reads them (a parity test keeps the two equal) ──

    private sealed record QuotaRole(string? Family, string Policy, IReadOnlyList<string?> FallbackFamilies,
        string? Provider = null, IReadOnlyList<string>? Requires = null, IReadOnlyList<string?>? FallbackProviders = null);

    private static IReadOnlyList<string> StringList(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [];

    private static Dictionary<string, QuotaRole> QuotaRoles(JsonElement root)
    {
        var map = new Dictionary<string, QuotaRole>(StringComparer.Ordinal);
        if (!root.TryGetProperty("roles", out var roles) || roles.ValueKind != JsonValueKind.Object) return map;
        foreach (var r in roles.EnumerateObject())
        {
            if (r.Value.ValueKind != JsonValueKind.Object) continue;
            var provider = r.Value.TryGetProperty("provider", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : "claude-cli";
            var policy = r.Value.TryGetProperty("onQuotaOut", out var q) && q.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(q.GetString())
                ? q.GetString()!.Trim().ToLowerInvariant() : TaskBoard.Board.Quota.QuotaPolicy.Wait;
            var fallbacks = new List<string?>();
            var fallbackProviders = new List<string?>();
            if (r.Value.TryGetProperty("fallbacks", out var fb) && fb.ValueKind == JsonValueKind.Array)
                foreach (var f in fb.EnumerateArray())
                {
                    var fprovider = f.ValueKind == JsonValueKind.Object && f.TryGetProperty("provider", out var fp) && fp.ValueKind == JsonValueKind.String
                        ? fp.GetString() : null;
                    fallbackProviders.Add(fprovider);
                    fallbacks.Add(fprovider is null ? null : TaskBoard.Board.Quota.QuotaFamily.Of(fprovider));
                }
            map[r.Name] = new QuotaRole(TaskBoard.Board.Quota.QuotaFamily.Of(provider), policy, fallbacks, provider,
                StringList(r.Value, "requires"), fallbackProviders);
        }
        return map;
    }

    private static TaskBoard.Board.Quota.QuotaStateSpec QuotaSpec(string stateName, string gate, JsonElement state,
        Dictionary<string, QuotaRole> roles, string? mergeRole, Func<string?, IReadOnlyList<string>, bool>? canRun = null)
    {
        var list = new List<TaskBoard.Board.Quota.QuotaRoleSpec>();
        void Simple(string? key, string use = "main")
        {
            if (key is null || !roles.TryGetValue(key, out var r)) return;
            // H3: a fallback no worker can run is not a way out of a quota hold.
            var keep = Enumerable.Range(0, r.FallbackFamilies.Count)
                .Where(i => canRun is null || r.FallbackProviders is null || canRun(r.FallbackProviders[i], r.Requires ?? [])).ToList();
            list.Add(new TaskBoard.Board.Quota.QuotaRoleSpec(key, r.Family is null ? [] : [r.Family], r.Policy,
                keep.Select(i => r.FallbackFamilies[i]).ToList(), Use: use,
                FallbackProviders: r.FallbackProviders is null ? null : keep.Select(i => r.FallbackProviders[i]).ToList()));
        }
        static string? Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

        foreach (var step in Items(state, "steps"))
        {
            // Slots and candidates (legacy `candidates` is one slot): a chain, held only when every family of it is out.
            var chains = Items(step, "slots").Select(sl => (Candidates: Items(sl, "candidates").ToList(), Evaluator: sl.TryGetProperty("evaluator", out var ev) ? ev : default)).ToList();
            var legacy = Items(step, "candidates").ToList();
            if (legacy.Count > 0)
                chains.Add((legacy, step.TryGetProperty("evaluator", out var le) ? le : default));
            if (chains.Count > 0)
            {
                var candidateFamilies = chains.SelectMany(c => c.Candidates).Select(c => TaskBoard.Board.Quota.QuotaFamily.Of(Str(c, "provider"))).ToList();
                var families = candidateFamilies.Where(f => f is not null).Select(f => f!).Distinct(StringComparer.Ordinal).ToList();
                list.Add(new TaskBoard.Board.Quota.QuotaRoleSpec(Str(step, "role") ?? "", families, TaskBoard.Board.Quota.QuotaPolicy.Wait, [],
                    Chain: true, QuotaFree: candidateFamilies.Any(f => f is null)));
                foreach (var c in chains) Simple(Str(c.Evaluator, "role"), "evaluator");
            }
            else Simple(Str(step, "role"));
        }
        if (state.TryGetProperty("gateCheck", out var gc)) Simple(Str(gc, "role"));
        foreach (var opt in Items(state, "optionalSteps")) Simple(Str(opt, "role"));
        if (string.Equals(gate, "system_merge", StringComparison.OrdinalIgnoreCase)) Simple(mergeRole, "merge");
        return new TaskBoard.Board.Quota.QuotaStateSpec(stateName, list);
    }

    /// <summary>
    /// What a worker needs to run a card in this state (P4-2, A1): the worker's <c>CapabilitySpecs.For</c>, read from the JSON.
    /// A parity test keeps the two equal. The merge resolver and fallback roles are not included.
    /// </summary>
    private static TaskBoard.Board.Capabilities.CapabilityStateSpec NeedSpec(string gate, JsonElement state, Dictionary<string, QuotaRole> roles)
    {
        var providers = new List<string?>();
        var capRoles = new List<TaskBoard.Board.Capabilities.CapabilityRole>();
        static string? Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];
        void Role(string? key, bool withProvider, bool swappable)
        {
            if (key is null || !roles.TryGetValue(key, out var r)) return;
            capRoles.Add(new TaskBoard.Board.Capabilities.CapabilityRole(key, withProvider ? r.Provider : null, r.Requires, swappable && withProvider));
        }

        foreach (var step in Items(state, "steps"))
        {
            var chains = Items(step, "slots").Select(sl => (Candidates: Items(sl, "candidates").ToList(), Evaluator: sl.TryGetProperty("evaluator", out var ev) ? ev : default)).ToList();
            var legacy = Items(step, "candidates").ToList();
            if (legacy.Count > 0)
                chains.Add((legacy, step.TryGetProperty("evaluator", out var le) ? le : default));
            if (chains.Count > 0)
            {
                Role(Str(step, "role"), withProvider: false, swappable: false);
                foreach (var c in chains)
                {
                    foreach (var cand in c.Candidates) providers.Add(Str(cand, "provider"));
                    Role(Str(c.Evaluator, "role"), withProvider: true, swappable: false);
                }
            }
            else Role(Str(step, "role"), withProvider: true, swappable: true);
        }
        if (state.TryGetProperty("gateCheck", out var gc)) Role(Str(gc, "role"), withProvider: true, swappable: true);
        foreach (var opt in Items(state, "optionalSteps")) Role(Str(opt, "role"), withProvider: true, swappable: true);
        return new TaskBoard.Board.Capabilities.CapabilityStateSpec(capRoles, providers, StringList(state, "requires"),
            string.Equals(gate, "step_loop", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The providers the first executor call of a state may run on (P4-4, M2): the candidates of its first slot, else the first step's
    /// role. Empty for a state that calls no executor. A parity test keeps it equal to the worker's <c>ResourceSpecs.FirstCall</c>.
    /// </summary>
    /// <summary>The role of the first call when it is one plain role (no slots or candidates on the first step): the one quota can swap.</summary>
    private static string? FirstRole(string gate, JsonElement state)
    {
        if (!string.Equals(gate, "agent_run", StringComparison.OrdinalIgnoreCase) && !string.Equals(gate, "step_loop", StringComparison.OrdinalIgnoreCase)) return null;
        if (!state.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array || steps.GetArrayLength() == 0) return null;
        var step = steps[0];
        if (step.TryGetProperty("slots", out var sl) && sl.ValueKind == JsonValueKind.Array && sl.GetArrayLength() > 0) return null;
        if (step.TryGetProperty("candidates", out var cs) && cs.ValueKind == JsonValueKind.Array && cs.GetArrayLength() > 0) return null;
        return step.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
    }

    private static IReadOnlyList<string?> FirstCall(string gate, JsonElement state, Dictionary<string, QuotaRole> roles)
    {
        if (!string.Equals(gate, "agent_run", StringComparison.OrdinalIgnoreCase) && !string.Equals(gate, "step_loop", StringComparison.OrdinalIgnoreCase))
            return [];
        if (!state.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array || steps.GetArrayLength() == 0) return [];
        var step = steps[0];
        static string? Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static List<JsonElement> Items(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().ToList() : [];

        var slots = Items(step, "slots");
        var first = slots.Count > 0 ? Items(slots[0], "candidates") : Items(step, "candidates");
        if (first.Count > 0) return first.Select(c => Str(c, "provider")).ToList();
        return Str(step, "role") is { } role && roles.TryGetValue(role, out var r) ? [r.Provider] : [];
    }

    /// <summary>The column a transition moves to: the string itself, or the first <c>moveToColumn</c> of an action array.</summary>
    private static string? MoveTarget(JsonElement t)
    {
        if (t.ValueKind == JsonValueKind.String) return t.GetString();
        if (t.ValueKind != JsonValueKind.Array) return null;
        foreach (var a in t.EnumerateArray())
            if (a.ValueKind == JsonValueKind.Object
                && a.TryGetProperty("type", out var ty) && string.Equals(ty.GetString(), "moveToColumn", StringComparison.OrdinalIgnoreCase)
                && a.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
        return null;
    }
}

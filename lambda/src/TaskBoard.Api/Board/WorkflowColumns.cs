using System.Text.Json;

namespace TaskBoard.Api.Board;

public sealed record WorkflowColumn(string Name, string GateType, int PipelineOrder);

/// <summary>A step of a workflow state. <c>Section</c> is the explicit <c>section</c> key, if the file sets one.</summary>
public sealed record WorkflowStepInfo(string Name, string? Section, bool ProducesContract);

/// <summary>
/// One workflow state as the API needs it to explain a decision. <c>Name</c> is the state's <c>name</c> (what the worker writes
/// to <c>card_event.state_name</c>), <c>Key</c> its dictionary key. <c>Transitions</c> maps an outcome (case-insensitive) to the
/// column it moves the card to (an array form uses its first <c>moveToColumn</c>).
/// </summary>
public sealed record WorkflowStateInfo(string Key, string Name, string Column, string GateType,
    IReadOnlyList<WorkflowStepInfo> Steps, IReadOnlyDictionary<string, string> Transitions);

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

    public WorkflowColumns(IReadOnlyList<WorkflowColumn> columns, string? stepLoopColumn = null, string? contractColumn = null,
        IReadOnlyList<string>? cardTypes = null, IReadOnlyList<WorkflowStateInfo>? states = null)
    {
        Columns = columns;
        StepLoopColumn = stepLoopColumn;
        ContractColumn = contractColumn;
        CardTypes = cardTypes ?? [];
        States = states ?? [];
        TerminalColumns = States.Where(s => s.GateType == "terminal").Select(s => s.Column).ToHashSet(StringComparer.OrdinalIgnoreCase);
        ManualEntryColumns = States.Where(s => s.GateType == "manual_entry").Select(s => s.Column).ToHashSet(StringComparer.OrdinalIgnoreCase);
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
                        produces));
                }
                if (stepInfos.Any(x => x.ProducesContract)) contract ??= name;
            }
            var transitions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (s.TryGetProperty("transitions", out var trs) && trs.ValueKind == JsonValueKind.Object)
                foreach (var t in trs.EnumerateObject())
                    if (MoveTarget(t.Value) is { } target) transitions[t.Name] = target;
            var stateName = s.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nm.GetString())
                ? nm.GetString()! : state.Name;
            states.Add(new WorkflowStateInfo(state.Name, stateName, name, gate, stepInfos, transitions));
            if (columns.Any(x => x.Name == name)) continue;
            var order = s.TryGetProperty("pipelineOrder", out var o) && o.TryGetInt32(out var oi) ? oi : 0;
            columns.Add(new WorkflowColumn(name, gate, order));
        }
        if (columns.Count == 0) throw new InvalidOperationException($"Workflow '{path}' defines no states.");
        logger.LogInformation("Loaded {Count} board columns from {Path}", columns.Count, path);
        var types = doc.RootElement.TryGetProperty("cardTypes", out var ct) && ct.ValueKind == JsonValueKind.Object
            ? ct.EnumerateObject().Select(t => t.Name.ToLowerInvariant()).ToList()
            : [];
        return new WorkflowColumns(columns, stepLoop, contract, types, states);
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

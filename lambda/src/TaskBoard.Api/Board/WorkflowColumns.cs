using System.Text.Json;

namespace TaskBoard.Api.Board;

public sealed record WorkflowColumn(string Name, string GateType, int PipelineOrder);

/// <summary>
/// Board columns from the worker's workflow file (<c>WorkflowConfigPath</c>), in declaration order.
/// Reads only <c>states.*.{column,gateType,pipelineOrder}</c>; the worker owns full validation.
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

    public WorkflowColumns(IReadOnlyList<WorkflowColumn> columns, string? stepLoopColumn = null, string? contractColumn = null,
        IReadOnlyList<string>? cardTypes = null)
    {
        Columns = columns;
        StepLoopColumn = stepLoopColumn;
        ContractColumn = contractColumn;
        CardTypes = cardTypes ?? [];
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
            if (s.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array &&
                steps.EnumerateArray().Any(st => st.TryGetProperty("producesContract", out var pc) && pc.ValueKind == JsonValueKind.True))
                contract ??= name;
            if (columns.Any(x => x.Name == name)) continue;
            var order = s.TryGetProperty("pipelineOrder", out var o) && o.TryGetInt32(out var oi) ? oi : 0;
            columns.Add(new WorkflowColumn(name, gate, order));
        }
        if (columns.Count == 0) throw new InvalidOperationException($"Workflow '{path}' defines no states.");
        logger.LogInformation("Loaded {Count} board columns from {Path}", columns.Count, path);
        var types = doc.RootElement.TryGetProperty("cardTypes", out var ct) && ct.ValueKind == JsonValueKind.Object
            ? ct.EnumerateObject().Select(t => t.Name.ToLowerInvariant()).ToList()
            : [];
        return new WorkflowColumns(columns, stepLoop, contract, types);
    }
}

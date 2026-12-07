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

    public WorkflowColumns(IReadOnlyList<WorkflowColumn> columns) => Columns = columns;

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
        foreach (var state in doc.RootElement.GetProperty("states").EnumerateObject())
        {
            var s = state.Value;
            var name = s.TryGetProperty("column", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()! : state.Name;
            if (columns.Any(x => x.Name == name)) continue;
            var gate = s.TryGetProperty("gateType", out var g) ? g.GetString() ?? "" : "";
            var order = s.TryGetProperty("pipelineOrder", out var o) && o.TryGetInt32(out var oi) ? oi : 0;
            columns.Add(new WorkflowColumn(name, gate, order));
        }
        if (columns.Count == 0) throw new InvalidOperationException($"Workflow '{path}' defines no states.");
        logger.LogInformation("Loaded {Count} board columns from {Path}", columns.Count, path);
        return new WorkflowColumns(columns);
    }
}

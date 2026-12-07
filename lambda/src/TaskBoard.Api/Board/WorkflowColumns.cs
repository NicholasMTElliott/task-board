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

    public bool Contains(string column) =>
        Columns.Count == 0 || Columns.Any(c => string.Equals(c.Name, column, StringComparison.Ordinal));

    public static WorkflowColumns Load(string? path, ILogger logger)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            logger.LogWarning("WorkflowConfigPath '{Path}' not found; columns are unrestricted.", path);
            return new WorkflowColumns([]);
        }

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
        logger.LogInformation("Loaded {Count} board columns from {Path}", columns.Count, path);
        return new WorkflowColumns(columns);
    }
}

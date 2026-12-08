namespace TaskBoard.Worker.Clients;

/// <summary>
/// The one rule for "is this blocker done?", shared by the worker's <c>DependencyGuard</c> and the web API so the board never
/// shows a blocker the worker would not enforce (or hides one it would). A blocker is satisfied when its column is one of
/// the satisfied columns, or when it is closed as completed (a card closed as not planned still blocks).
/// </summary>
public static class DependencySatisfaction
{
    /// <summary>Closed with no reason or reason "completed".</summary>
    public static bool IsClosedSatisfied(CardDependency blocker) =>
        blocker.IsClosed == true
        && (blocker.StateReason is null
            || string.Equals(blocker.StateReason, "completed", StringComparison.OrdinalIgnoreCase));

    /// <summary><paramref name="satisfiedColumns"/> should compare case-insensitively.</summary>
    public static bool IsSatisfied(CardDependency blocker, IReadOnlySet<string> satisfiedColumns) =>
        (blocker.ColumnId is not null && satisfiedColumns.Contains(blocker.ColumnId))
        || IsClosedSatisfied(blocker);
}

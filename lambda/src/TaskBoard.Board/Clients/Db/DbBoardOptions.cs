namespace TaskBoard.Worker.Clients;

/// <summary>
/// Options for <c>BoardProvider=db</c>: the self-hosted board stored in Postgres
/// (tables from V26). Requires <c>Database:ConnectionString</c>.
/// </summary>
public sealed class DbBoardOptions
{
    public const string SectionName = "DbBoard";

    /// <summary>Project slug (board_project.project_id). Also the tenant identifier and the polling board id.</summary>
    public string Project { get; init; } = "";

    /// <summary>Display name used when the project row is first created. Defaults to <see cref="Project"/>.</summary>
    public string? ProjectName { get; init; }

    /// <summary>Column for new cards when the request has no target column.</summary>
    public string DefaultColumn { get; init; } = "Backlog";

    /// <summary>Name the agent writes comments as and resolves for <c>{{agent}}</c>.</summary>
    public string AgentUser { get; init; } = "aiboard-agent";

    /// <summary>Stored as <c>board_comment.author_kind</c>: <c>agent</c> (worker) or <c>human</c> (web API on a user's behalf).</summary>
    public string CommentAuthorKind { get; init; } = "agent";
}

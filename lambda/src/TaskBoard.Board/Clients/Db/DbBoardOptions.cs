namespace TaskBoard.Worker.Clients;

/// <summary>
/// Options for <c>BoardProvider=db</c>: the self-hosted board stored in Postgres
/// (tables from V26). Requires <c>Database:ConnectionString</c>.
/// </summary>
public sealed class DbBoardOptions
{
    public const string SectionName = "DbBoard";

    /// <summary>Project slug (board_project.project_id). Also the run-data key and the polling board id.</summary>
    public string Project { get; init; } = "";

    /// <summary>Display name used when the project row is first created. Defaults to <see cref="Project"/>.</summary>
    public string? ProjectName { get; init; }

    /// <summary>Column for new cards when the request has no target column.</summary>
    public string DefaultColumn { get; init; } = "Backlog";

    /// <summary>Name the worker writes run-log events as and resolves for <c>{{agent}}</c>; for the web API, the signed-in user (comment author).</summary>
    public string AgentUser { get; init; } = "aiboard-agent";

    /// <summary>Who creates the cards this client makes: <c>owner</c> (the web API) or <c>agent</c> (the worker). Stored as <c>board_card.created_kind</c> (V42).</summary>
    public string CreatedKind { get; init; } = "owner";
}

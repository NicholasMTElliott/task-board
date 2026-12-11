namespace TaskBoard.Worker.Clients;

/// <summary>
/// Configuration for the PostgreSQL database connection.
/// Used by run tracking (IRunStore) and metrics queries (IMetricsStore).
/// </summary>
public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    /// <summary>Without a password. The password comes from <see cref="PasswordFile"/>, <c>AIBOARD_DB_PASSWORD_FILE</c> or <c>~/.aiboard/db-password</c> (see <c>TaskBoard.Board.DatabaseConnection</c>).</summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>File holding the password (optional).</summary>
    public string? PasswordFile { get; set; }
}

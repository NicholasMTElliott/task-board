using Npgsql;

namespace TaskBoard.Worker.Tests.Helpers;

/// <summary>Shared access to the docker-compose Postgres for DB tests (override with TASKBOARD_TEST_PG_CONNECTION).</summary>
internal static class TestDb
{
    public static string ConnectionString { get; } =
        Environment.GetEnvironmentVariable("TASKBOARD_TEST_PG_CONNECTION")
        ?? "Host=localhost;Port=5432;Database=aiboard;Username=aiboard;Password=aiboard;Include Error Detail=true";

    /// <summary>Opens a data source, or returns null when Postgres is unreachable (tests skip).</summary>
    public static async Task<NpgsqlDataSource?> TryOpenAsync()
    {
        try
        {
            var ds = NpgsqlDataSource.Create(ConnectionString);
            await using var conn = await ds.OpenConnectionAsync();
            return ds;
        }
        catch
        {
            return null;
        }
    }

    public static async Task EnsureProjectAsync(NpgsqlDataSource ds, string id, string? name = null)
    {
        await using var cmd = ds.CreateCommand(
            "INSERT INTO board_project (project_id, name) VALUES ($1, $2) ON CONFLICT DO NOTHING");
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(name ?? id);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Deletes the project's cards and the project. Runs, steps and dependency waits cascade.</summary>
    public static async Task DeleteProjectAsync(NpgsqlDataSource ds, string id)
    {
        await using var cards = ds.CreateCommand("DELETE FROM board_card WHERE project_id = $1");
        cards.Parameters.AddWithValue(id);
        await cards.ExecuteNonQueryAsync();
        await using var proj = ds.CreateCommand("DELETE FROM board_project WHERE project_id = $1");
        proj.Parameters.AddWithValue(id);
        await proj.ExecuteNonQueryAsync();
    }
}

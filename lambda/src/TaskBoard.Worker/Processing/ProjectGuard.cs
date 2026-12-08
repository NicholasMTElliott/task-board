using Npgsql;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Processing;

/// <summary>A worker for a project that is not on the board would poll an empty project forever. Refuse instead.</summary>
internal static class ProjectGuard
{
    /// <summary>Null when the project row exists; otherwise the message to show (it names the init command).</summary>
    public static async Task<string?> CheckAsync(NpgsqlDataSource db, ProjectKey project, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("SELECT 1 FROM board_project WHERE project_id = $1");
        cmd.Parameters.AddWithValue(project.Id);
        if (await cmd.ExecuteScalarAsync(ct) is not null) return null;
        return $"Project '{project.Id}' is not on the board. Create it: aiboard --mode init --project {project.Id} " +
               "--workspace <repo> (or pwsh scripts/start.ps1 -Workspace <repo>).";
    }
}

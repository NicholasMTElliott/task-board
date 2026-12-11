using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Npgsql;
using TaskBoard.Board;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Processing;

/// <summary>
/// <c>--mode init --project &lt;slug&gt; --workspace &lt;repo&gt; [--force]</c>: makes a repo ready on the board.
/// Creates the <c>board_project</c> row if missing and records <c>DbBoard.Project</c> in
/// <c>&lt;repo&gt;/.aiboard/appsettings.json</c> (other keys kept). Runs before the host is built.
/// Idempotent. Exit 0 = ready; 1 = refused or failed (nothing half-done: the file conflict is
/// checked before the project row is inserted).
/// </summary>
internal static class InitRunner
{
    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
    };

    public static async Task<int> RunAsync(
        IConfiguration config, TextWriter output, TextWriter error, CancellationToken ct)
    {
        // 1. Project id.
        var project = config["DbBoard:Project"];
        if (!ProjectSlug.IsValid(project))
        {
            await error.WriteLineAsync(string.IsNullOrWhiteSpace(project)
                ? "init needs --project <slug>. Project id: lowercase letters, digits and dashes (e.g. my-app)."
                : $"'{project}' is not a valid project id. Use lowercase letters, digits and dashes, starting with a letter or digit (e.g. my-app), at most 63 characters.");
            return 1;
        }

        // 2. Workspace must be a git repo with a commit (worktrees need HEAD).
        var workspaceRaw = config["AgentWorkspacePath"];
        if (string.IsNullOrWhiteSpace(workspaceRaw))
        {
            await error.WriteLineAsync("init needs --workspace <path to the repo agents will work on>.");
            return 1;
        }
        var workspaceArg = CliDefinitions.ResolvePath(workspaceRaw);
        if (!Directory.Exists(workspaceArg))
        {
            await error.WriteLineAsync($"Workspace '{workspaceArg}' does not exist.");
            return 1;
        }
        var repo = await GitTopLevelAsync(workspaceArg, ct);
        if (repo is null)
        {
            await error.WriteLineAsync($"Workspace '{workspaceArg}' is not a git repository. Run: git init \"{workspaceArg}\"");
            return 1;
        }
        if (!await HasCommitAsync(repo, ct))
        {
            await error.WriteLineAsync(
                $"The repository at '{repo}' has no commit yet. Run: git -C \"{repo}\" commit --allow-empty -m start");
            return 1;
        }

        // 3. File conflict first, before anything is written anywhere.
        var force = string.Equals(config["Force"], "true", StringComparison.OrdinalIgnoreCase);
        var settingsPath = Path.Combine(repo, ".aiboard", "appsettings.json");
        JsonObject root;
        string? recorded;
        try
        {
            (root, recorded) = ReadSettings(settingsPath);
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException)
        {
            await error.WriteLineAsync(
                $"Cannot read '{settingsPath}': {e.Message} Fix or delete the file, then run init again.");
            return 1;
        }
        if (recorded is not null && recorded != project && !force)
        {
            await error.WriteLineAsync(
                $"'{settingsPath}' already names project '{recorded}', not '{project}'. " +
                "Nothing was changed. Use --force to switch this repo to the new project.");
            return 1;
        }

        // 4. Database.
        var connectionString = config["Database:ConnectionString"];
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            await error.WriteLineAsync("Database:ConnectionString is not set (appsettings.json, env var Database__ConnectionString, or --db-connection).");
            return 1;
        }
        NpgsqlConnectionStringBuilder csb;
        try { csb = new NpgsqlConnectionStringBuilder(connectionString); }
        catch (Exception e) when (e is ArgumentException or FormatException)
        {
            await error.WriteLineAsync("Database:ConnectionString is not a valid Postgres connection string.");
            return 1;
        }
        var target = $"{csb.Host}:{csb.Port}/{csb.Database}"; // never the password

        ResolvedDatabase database;
        try { database = DatabaseConnection.Resolve(config, onSecret: SecretRedactor.Register); }
        catch (DatabasePasswordException e)
        {
            await error.WriteLineAsync(e.Message);
            return 1;
        }

        bool created;
        await using var ds = NpgsqlDataSource.Create(database.ConnectionString);
        try
        {
            await using (var probe = ds.CreateCommand("SELECT to_regclass('board_project') IS NOT NULL"))
            {
                if (await probe.ExecuteScalarAsync(ct) is not true)
                {
                    await error.WriteLineAsync("The database has no board tables. Run the migrations: docker compose run --rm migrate");
                    return 1;
                }
            }
            await using var insert = ds.CreateCommand(
                "INSERT INTO board_project (project_id, name) VALUES ($1, $1) ON CONFLICT (project_id) DO NOTHING");
            insert.Parameters.AddWithValue(project!);
            created = await insert.ExecuteNonQueryAsync(ct) > 0;
        }
        catch (Exception e) when (e is NpgsqlException or System.Net.Sockets.SocketException or TimeoutException or InvalidOperationException)
        {
            if (database.Describe(e) is { } passwordProblem)
            {
                await error.WriteLineAsync(passwordProblem);
                return 1;
            }
            await error.WriteLineAsync(
                $"Postgres is not reachable at {target}. Start it: docker compose up -d postgres, then docker compose run --rm migrate.");
            return 1;
        }

        // 5. Record the project in the repo (skip when already equal).
        if (recorded != project)
        {
            var dbBoardKey = FindKey(root, "DbBoard") ?? "DbBoard";
            if (root[dbBoardKey] is not JsonObject dbBoard)
            {
                dbBoard = new JsonObject();
                root[dbBoardKey] = dbBoard;
            }
            dbBoard[FindKey(dbBoard, "Project") ?? "Project"] = project;
            try
            {
                await WriteAtomicAsync(settingsPath, root.ToJsonString(WriteOptions) + "\n", ct);
            }
            catch (Exception e)
            {
                if (created) await TryDeleteProjectAsync(ds, project!);
                if (e is IOException or UnauthorizedAccessException)
                {
                    await error.WriteLineAsync(
                        $"Cannot write '{settingsPath}': {e.Message} " +
                        (created ? "The project created by this run was removed again. " : "") +
                        "Fix the file's permissions, then run init again.");
                    return 1;
                }
                throw;
            }
        }

        await output.WriteLineAsync(created ? $"Created project {project}" : $"Project {project} already exists");
        await output.WriteLineAsync($"Project:   {project}");
        await output.WriteLineAsync($"Workspace: {repo}");
        await output.WriteLineAsync($"Recorded in {settingsPath}");
        await output.WriteLineAsync("Keep .aiboard/ out of git except this file. Add to the repo's .gitignore:");
        await output.WriteLineAsync("  .aiboard/*");
        await output.WriteLineAsync("  !.aiboard/workflow.json");
        await output.WriteLineAsync("  !.aiboard/appsettings.json");
        await output.WriteLineAsync($"Start agents: pwsh scripts/start.ps1 -Workspace \"{repo}\"");
        return 0;
    }

    /// <summary>The file's root object and its DbBoard.Project (null when absent). Missing file = empty object.</summary>
    private static (JsonObject Root, string? Project) ReadSettings(string path)
    {
        if (!File.Exists(path)) return (new JsonObject(), null);
        var text = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(text)) return (new JsonObject(), null);
        var node = JsonNode.Parse(text, documentOptions: ReadOptions);
        if (node is not JsonObject root)
            throw new InvalidDataException("the file is not a JSON object.");
        // The worker's configuration loader is case-insensitive: match the same way.
        var dbBoardKey = FindKey(root, "DbBoard");
        if (dbBoardKey is null || root[dbBoardKey] is null) return (root, null);
        if (root[dbBoardKey] is not JsonObject dbBoard)
            throw new InvalidDataException($"'{dbBoardKey}' is not an object.");
        var projectKey = FindKey(dbBoard, "Project");
        var p = projectKey is null ? null : dbBoard[projectKey];
        if (p is null) return (root, null);
        if (p is not JsonValue v || !v.TryGetValue<string>(out var s))
            throw new InvalidDataException("'DbBoard.Project' is not a string.");
        return (root, string.IsNullOrWhiteSpace(s) ? null : s);
    }

    /// <summary>The existing key matching <paramref name="name"/> ignoring case; null if none; throws if several.</summary>
    private static string? FindKey(JsonObject obj, string name)
    {
        var hits = obj.Select(kv => kv.Key)
            .Where(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (hits.Count > 1)
            throw new InvalidDataException($"keys {string.Join(" and ", hits.Select(h => $"'{h}'"))} differ only by case.");
        return hits.Count == 1 ? hits[0] : null;
    }

    /// <summary>Temp file in the same directory, then replace: an interrupted write never truncates the target.</summary>
    private static async Task WriteAtomicAsync(string path, string content, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var exists = File.Exists(path);
        if (exists && File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
            throw new UnauthorizedAccessException("the file is read-only.");
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, content, new UTF8Encoding(false), ct);
            if (exists) File.Replace(tmp, path, null);
            else File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
        }
    }

    private static async Task TryDeleteProjectAsync(NpgsqlDataSource ds, string project)
    {
        try
        {
            await using var del = ds.CreateCommand("DELETE FROM board_project WHERE project_id = $1");
            del.Parameters.AddWithValue(project);
            await del.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch { /* best effort: the row stays, the next init run reuses it */ }
    }

    private static async Task<string?> GitTopLevelAsync(string path, CancellationToken ct)
    {
        try
        {
            var (code, stdout, _) = await ProcessRunner.RunProcessAsync(
                "git", ["-C", path, "rev-parse", "--show-toplevel"], path, 30, ct);
            var top = stdout.Trim();
            return code == 0 && top.Length > 0 ? Path.GetFullPath(top) : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null; // git is not installed
        }
    }

    private static async Task<bool> HasCommitAsync(string repo, CancellationToken ct)
    {
        var (code, _, _) = await ProcessRunner.RunProcessAsync(
            "git", ["-C", repo, "rev-parse", "--verify", "--quiet", "HEAD"], repo, 30, ct);
        return code == 0;
    }
}

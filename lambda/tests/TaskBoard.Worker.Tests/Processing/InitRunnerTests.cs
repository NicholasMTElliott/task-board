using Microsoft.Extensions.Configuration;
using Npgsql;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// <c>--mode init</c>: real Postgres + real temp git repos. Skipped (returns early) when the DB is down,
/// unless AIBOARD_TEST_REQUIRE_DB=1.
/// </summary>
public class InitRunnerTests : IAsyncLifetime
{
    private readonly List<string> _dirs = [];
    private readonly List<string> _projects = [];
    private NpgsqlDataSource? _ds;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_ds is not null)
        {
            foreach (var p in _projects)
                try { await TestDb.DeleteProjectAsync(_ds, p); } catch { /* best effort */ }
            await _ds.DisposeAsync();
        }
        foreach (var d in _dirs)
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal); // git object files are read-only
                Directory.Delete(d, recursive: true);
            }
            catch { /* best effort */ }
        }
    }

    private string NewProject()
    {
        var p = "init-" + Guid.NewGuid().ToString("N")[..10];
        _projects.Add(p);
        return p;
    }

    private string NewDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "aiboard-init-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(d);
        _dirs.Add(d);
        return d;
    }

    private string NewRepo(bool commit = true)
    {
        var d = NewDir();
        TestGitHelper.RunGitSync(d, "init");
        if (commit)
            TestGitHelper.RunGitSync(d, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "--allow-empty", "-m", "start");
        return d;
    }

    private static IConfiguration Config(string? project, string? workspace, bool force = false, string? connection = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = connection ?? TestDb.ConnectionString,
        };
        if (project is not null) values["DbBoard:Project"] = project;
        if (workspace is not null) values["AgentWorkspacePath"] = workspace;
        if (force) values["Force"] = "true";
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static async Task<(int Exit, string Out, string Err)> RunAsync(IConfiguration c)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var exit = await InitRunner.RunAsync(c, o, e, CancellationToken.None);
        return (exit, o.ToString(), e.ToString());
    }

    private async Task<bool> RowExistsAsync(string project)
    {
        await using var cmd = _ds!.CreateCommand("SELECT 1 FROM board_project WHERE project_id = $1");
        cmd.Parameters.AddWithValue(project);
        return await cmd.ExecuteScalarAsync() is not null;
    }

    private static string SettingsPath(string repo) => Path.Combine(repo, ".aiboard", "appsettings.json");

    private async Task<bool> OpenAsync()
    {
        _ds = await TestDb.TryOpenAsync();
        return _ds is not null;
    }

    [Fact]
    public async Task Fresh_CreatesRowAndFile_ExitZero()
    {
        if (!await OpenAsync()) return;
        var repo = NewRepo();
        var project = NewProject();

        var (exit, output, err) = await RunAsync(Config(project, repo));

        Assert.True(exit == 0, err);
        Assert.Contains($"Created project {project}", output);
        Assert.Contains(project, output);
        Assert.True(await RowExistsAsync(project));
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(SettingsPath(repo)));
        Assert.Equal(project, doc.RootElement.GetProperty("DbBoard").GetProperty("Project").GetString());
        Assert.DoesNotContain("aiboard;", output); // never the connection string / password
    }

    [Fact]
    public async Task SecondRun_IsIdempotent_FileUntouched()
    {
        if (!await OpenAsync()) return;
        var repo = NewRepo();
        var project = NewProject();
        Assert.Equal(0, (await RunAsync(Config(project, repo))).Exit);
        var before = File.ReadAllBytes(SettingsPath(repo));
        var stamp = File.GetLastWriteTimeUtc(SettingsPath(repo));

        var (exit, output, _) = await RunAsync(Config(project, repo));

        Assert.Equal(0, exit);
        Assert.Contains("already exists", output);
        Assert.Equal(before, File.ReadAllBytes(SettingsPath(repo)));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(SettingsPath(repo)));
    }

    [Fact]
    public async Task ExistingFileWithOtherKeys_KeepsThemAndAcceptsCommentsAndTrailingCommas()
    {
        if (!await OpenAsync()) return;
        var repo = NewRepo();
        var project = NewProject();
        Directory.CreateDirectory(Path.Combine(repo, ".aiboard"));
        File.WriteAllText(SettingsPath(repo), """
            {
              // operator notes
              "AgentExecutor": "docker-claude-cli",
              "DbBoard": { "ProjectName": "Mine", },
              /* block */
              "PollIntervalSeconds": 30,
            }
            """);

        var (exit, _, err) = await RunAsync(Config(project, repo));

        Assert.True(exit == 0, err);
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(SettingsPath(repo)));
        var root = doc.RootElement;
        Assert.Equal("docker-claude-cli", root.GetProperty("AgentExecutor").GetString());
        Assert.Equal(30, root.GetProperty("PollIntervalSeconds").GetInt32());
        Assert.Equal("Mine", root.GetProperty("DbBoard").GetProperty("ProjectName").GetString());
        Assert.Equal(project, root.GetProperty("DbBoard").GetProperty("Project").GetString());
        Assert.False(File.ReadAllBytes(SettingsPath(repo)).AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
    }

    [Fact]
    public async Task OtherProjectRecorded_RefusesWritesNothing_NoRowInserted()
    {
        if (!await OpenAsync()) return;
        var repo = NewRepo();
        var first = NewProject();
        var second = NewProject();
        Assert.Equal(0, (await RunAsync(Config(first, repo))).Exit);
        var before = File.ReadAllBytes(SettingsPath(repo));

        var (exit, _, err) = await RunAsync(Config(second, repo));

        Assert.Equal(1, exit);
        Assert.Contains(first, err);
        Assert.Contains(second, err);
        Assert.Equal(before, File.ReadAllBytes(SettingsPath(repo)));
        Assert.False(await RowExistsAsync(second));
    }

    [Fact]
    public async Task OtherProjectRecorded_WithForce_Replaces()
    {
        if (!await OpenAsync()) return;
        var repo = NewRepo();
        var first = NewProject();
        var second = NewProject();
        Assert.Equal(0, (await RunAsync(Config(first, repo))).Exit);

        var (exit, _, err) = await RunAsync(Config(second, repo, force: true));

        Assert.True(exit == 0, err);
        Assert.Contains($"\"{second}\"", File.ReadAllText(SettingsPath(repo)));
        Assert.DoesNotContain($"\"{first}\"", File.ReadAllText(SettingsPath(repo)));
        Assert.True(await RowExistsAsync(second));
    }

    [Fact]
    public async Task ExistingProjectRow_KeepsItsName()
    {
        if (!await OpenAsync()) return;
        var repo = NewRepo();
        var project = NewProject();
        await TestDb.EnsureProjectAsync(_ds!, project, "Nice Name");

        var (exit, output, _) = await RunAsync(Config(project, repo));

        Assert.Equal(0, exit);
        Assert.Contains("already exists", output);
        await using var cmd = _ds!.CreateCommand("SELECT name FROM board_project WHERE project_id = $1");
        cmd.Parameters.AddWithValue(project);
        Assert.Equal("Nice Name", await cmd.ExecuteScalarAsync());
    }

    [Fact]
    public async Task UnparsableFile_Refuses_NoRowInserted()
    {
        if (!await OpenAsync()) return;
        var repo = NewRepo();
        var project = NewProject();
        Directory.CreateDirectory(Path.Combine(repo, ".aiboard"));
        File.WriteAllText(SettingsPath(repo), "{ not json");

        var (exit, _, err) = await RunAsync(Config(project, repo));

        Assert.Equal(1, exit);
        Assert.Contains("appsettings.json", err);
        Assert.Equal("{ not json", File.ReadAllText(SettingsPath(repo)));
        Assert.False(await RowExistsAsync(project));
    }

    [Theory]
    [InlineData("Bad Slug")]
    [InlineData("-leading")]
    [InlineData("UPPER")]
    [InlineData("")]
    public async Task InvalidSlug_Exit1_NoFile(string slug)
    {
        var repo = NewRepo();

        var (exit, _, err) = await RunAsync(Config(slug, repo));

        Assert.Equal(1, exit);
        Assert.Contains("project", err, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(SettingsPath(repo)));
    }

    [Fact]
    public async Task NotARepo_Exit1_NoRowNoFile()
    {
        if (!await OpenAsync()) return;
        var dir = NewDir();
        var project = NewProject();

        var (exit, _, err) = await RunAsync(Config(project, dir));

        Assert.Equal(1, exit);
        Assert.Contains("not a git repository", err);
        Assert.False(File.Exists(SettingsPath(dir)));
        Assert.False(await RowExistsAsync(project));
    }

    [Fact]
    public async Task RepoWithoutCommit_Exit1_NoRowNoFile_NamesTheFix()
    {
        if (!await OpenAsync()) return;
        var repo = NewRepo(commit: false);
        var project = NewProject();

        var (exit, _, err) = await RunAsync(Config(project, repo));

        Assert.Equal(1, exit);
        Assert.Contains("commit --allow-empty", err);
        Assert.False(File.Exists(SettingsPath(repo)));
        Assert.False(await RowExistsAsync(project));
    }

    [Fact]
    public async Task MissingWorkspace_Exit1()
    {
        var (exit, _, err) = await RunAsync(Config("some-project", null));
        Assert.Equal(1, exit);
        Assert.Contains("--workspace", err);
    }

    [Fact]
    public async Task UnreachableDatabase_Exit1_NamesHostAndPort_NeverThePassword()
    {
        var repo = NewRepo();
        var conn = "Host=127.0.0.1;Port=1;Database=aiboard;Username=aiboard;Password=hunter2-secret;Timeout=3";

        var (exit, output, err) = await RunAsync(Config("some-project", repo, connection: conn));

        Assert.Equal(1, exit);
        Assert.Contains("127.0.0.1:1", err);
        Assert.DoesNotContain("hunter2-secret", err + output);
        Assert.False(File.Exists(SettingsPath(repo)));
    }

    [Fact]
    public async Task ReadOnlySettingsFile_Exit1_NoRowLeftBehind_FileUntouched()
    {
        if (!await OpenAsync()) return;
        var repo = NewRepo();
        var project = NewProject();
        Directory.CreateDirectory(Path.Combine(repo, ".aiboard"));
        File.WriteAllText(SettingsPath(repo), "{ \"AgentExecutor\": \"stub\" }");
        File.SetAttributes(SettingsPath(repo), FileAttributes.ReadOnly);
        try
        {
            var (exit, _, err) = await RunAsync(Config(project, repo));

            Assert.Equal(1, exit);
            Assert.Contains("Cannot write", err);
            Assert.False(await RowExistsAsync(project));
            Assert.Equal("{ \"AgentExecutor\": \"stub\" }", File.ReadAllText(SettingsPath(repo)));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(SettingsPath(repo))!, "*.tmp"));
        }
        finally { File.SetAttributes(SettingsPath(repo), FileAttributes.Normal); }
    }

    [Fact]
    public async Task ExistingKeysWithOtherCasing_AreMatchedAndSpellingKept()
    {
        if (!await OpenAsync()) return;
        var repo = NewRepo();
        var project = NewProject();
        Directory.CreateDirectory(Path.Combine(repo, ".aiboard"));
        File.WriteAllText(SettingsPath(repo), "{ \"dbboard\": { \"project\": \"old-one\", \"ProjectName\": \"Mine\" } }");

        var (exit, _, err) = await RunAsync(Config(project, repo, force: true));

        Assert.True(exit == 0, err);
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(SettingsPath(repo)));
        var db = doc.RootElement.GetProperty("dbboard");
        Assert.Equal(project, db.GetProperty("project").GetString());
        Assert.False(doc.RootElement.TryGetProperty("DbBoard", out _));
        Assert.False(db.TryGetProperty("Project", out _));
        Assert.Equal("Mine", db.GetProperty("ProjectName").GetString());
    }

    [Fact]
    public async Task ExistingProjectWithOtherCasing_ConflictCheckStillApplies()
    {
        if (!await OpenAsync()) return;
        var repo = NewRepo();
        var project = NewProject();
        Directory.CreateDirectory(Path.Combine(repo, ".aiboard"));
        File.WriteAllText(SettingsPath(repo), "{ \"DbBoard\": { \"project\": \"other-one\" } }");

        var (exit, _, err) = await RunAsync(Config(project, repo));

        Assert.Equal(1, exit);
        Assert.Contains("other-one", err);
        Assert.False(await RowExistsAsync(project));
    }

    [Theory]
    [InlineData("{ \"DbBoard\": {}, \"dbboard\": {} }")]
    [InlineData("{ \"DbBoard\": { \"Project\": \"a\", \"project\": \"b\" } }")]
    public async Task KeysDifferingOnlyByCase_AreRejected_BeforeTheDatabase(string json)
    {
        if (!await OpenAsync()) return;
        var repo = NewRepo();
        var project = NewProject();
        Directory.CreateDirectory(Path.Combine(repo, ".aiboard"));
        File.WriteAllText(SettingsPath(repo), json);

        var (exit, _, err) = await RunAsync(Config(project, repo, force: true));

        Assert.Equal(1, exit);
        Assert.Contains("differ only by case", err);
        Assert.Equal(json, File.ReadAllText(SettingsPath(repo)));
        Assert.False(await RowExistsAsync(project));
    }

    [Fact]
    public async Task WorkspaceIsSubfolder_FileWrittenAtRepoTopLevel()
    {
        if (!await OpenAsync()) return;
        var repo = NewRepo();
        var sub = Path.Combine(repo, "src", "app");
        Directory.CreateDirectory(sub);
        var project = NewProject();

        var (exit, _, err) = await RunAsync(Config(project, sub));

        Assert.True(exit == 0, err);
        Assert.True(File.Exists(SettingsPath(repo)));
        Assert.False(File.Exists(SettingsPath(sub)));
    }
}

using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Npgsql;
using TaskBoard.Board;

namespace TaskBoard.Worker.Tests.Helpers;

/// <summary>Base of every "the test database is wrong" error. Probes let it fail the test; they never skip on it.</summary>
public class TestDatabaseException(string message) : InvalidOperationException(message);

/// <summary>The environment names a database the tests refuse to use, or the connection could not be built.</summary>
public sealed class TestDatabaseConfigException(string message) : TestDatabaseException(message);

/// <summary>Postgres is reachable but the test database is missing, refused us, or is out of date.</summary>
public sealed class TestDatabaseNotReadyException(string message) : TestDatabaseException(message);

/// <summary>
/// The one place tests get a connection string for the docker-compose Postgres. Linked into TaskBoard.Api.Tests (one file, no copy).
/// Tests never use the live database by default: the name is <c>aiboard_test</c>, created by <c>scripts/test-db.ps1</c>.
/// <list type="bullet">
/// <item>TASKBOARD_TEST_PG_DATABASE picks another scratch database (<c>^aiboard_[a-z0-9_]{1,40}$</c>).</item>
/// <item>TASKBOARD_TEST_ALLOW_LIVE_DB=1 selects the live <c>aiboard</c> database. It may not be combined with TASKBOARD_TEST_PG_DATABASE.</item>
/// <item>TASKBOARD_TEST_PG_CONNECTION wins whole, but one naming the live database is refused without ALLOW_LIVE_DB=1.</item>
/// <item>The password comes from AIBOARD_DB_PASSWORD_FILE, else the owner file ~/.aiboard/db-password (the one owner file tests may read). No secret is registered.</item>
/// </list>
/// Postgres reachable but the database missing, out of date, or refusing us throws <see cref="TestDatabaseNotReadyException"/> from
/// <see cref="ConnectionString"/>; a configuration error throws <see cref="TestDatabaseConfigException"/>. Both are kept and rethrown on every access.
/// Postgres unreachable (refused, timed out) stays a quiet skip (a failure under AIBOARD_TEST_REQUIRE_DB=1) and is checked again after 30 seconds.
/// </summary>
internal static class TestDatabase
{
    public const string DefaultName = "aiboard_test";
    public const string LiveName = "aiboard";

    private static readonly Regex ScratchName = new(@"\Aaiboard_[a-z0-9_]{1,40}\z", RegexOptions.Compiled);

    /// <summary>Pure name resolution (the environment values are passed in so tests can cover every case).</summary>
    internal static string ResolveName(string? database, string? allowLive, string? connection)
    {
        var allow = allowLive?.Trim() == "1";
        database = database?.Trim();
        var hasDatabase = !string.IsNullOrEmpty(database);

        if (allow && hasDatabase)
            throw new TestDatabaseConfigException("TASKBOARD_TEST_ALLOW_LIVE_DB=1 cannot be combined with TASKBOARD_TEST_PG_DATABASE. Pick one.");

        if (!string.IsNullOrWhiteSpace(connection))
        {
            var named = new NpgsqlConnectionStringBuilder(connection).Database;
            // No Database key means Npgsql uses the user name: the live database.
            var name = string.IsNullOrWhiteSpace(named) ? LiveName : named;
            if (string.Equals(name, LiveName, StringComparison.OrdinalIgnoreCase) && !allow)
                throw new TestDatabaseConfigException(
                    "TASKBOARD_TEST_PG_CONNECTION names the live database 'aiboard'. Tests use a scratch database (pwsh scripts/test-db.ps1); set TASKBOARD_TEST_ALLOW_LIVE_DB=1 to use the live one on purpose.");
            return name;
        }

        if (allow) return LiveName;
        if (!hasDatabase) return DefaultName;
        if (!ScratchName.IsMatch(database!))
            throw new TestDatabaseConfigException(
                "TASKBOARD_TEST_PG_DATABASE must be a scratch database name: 'aiboard_' then lower-case letters, digits or '_' (1-40). Create one with scripts/test-db.ps1.");
        return database!;
    }

    /// <summary>The command that fixes a missing or out-of-date database. Only <c>aiboard_*</c> names are scratch databases.</summary>
    internal static string FixCommand(string name, bool reset) =>
        ScratchName.IsMatch(name)
            ? $"Run: pwsh scripts/test-db.ps1 -Name {name}{(reset ? " -Reset" : "")}"
            : "Run: pwsh scripts/db-password.ps1 ensure, then docker compose run --rm migrate (that is the live database; test-db.ps1 never touches it)";

    /// <summary>Null when the schema is at the newest migration (or the migration files could not be found); else what to tell the developer.</summary>
    internal static string? VersionProblem(int? have, int? want, string name) =>
        want is null || have == want
            ? null
            : $"Test database '{name}' is at schema version {have?.ToString() ?? "none"}, but the newest migration is V{want}. {FixCommand(name, reset: true)}";

    private static readonly object Gate = new();
    private static bool _configured;
    private static string _connectionString = "";
    private static string _name = DefaultName;
    private static TestDatabaseException? _problem;
    private static bool _verified;
    private static DateTime _retryAfter = DateTime.MinValue;

    /// <summary>The database the tests use.</summary>
    public static string DatabaseName
    {
        get { Initialize(); return _name; }
    }

    /// <summary>
    /// The connection string. Throws <see cref="TestDatabaseException"/> when the configuration is refused or the database is missing or
    /// out of date (a probe never swallows it). Returns normally when Postgres is unreachable, so the probe's own connect fails and skips.
    /// </summary>
    public static string ConnectionString
    {
        get
        {
            Initialize();
            if (_problem is not null) throw _problem;
            return _connectionString;
        }
    }

    /// <summary>
    /// Call from the catch of a DB probe. A readiness or configuration error always fails; so does Postgres saying the database or the
    /// schema is missing (3D000, 42P01). Anything else fails only under AIBOARD_TEST_REQUIRE_DB=1.
    /// </summary>
    public static void FailIfRequired(Exception cause)
    {
        for (Exception? e = cause; e is not null; e = e.InnerException)
        {
            if (e is TestDatabaseException) throw new TestDatabaseException(e.Message);
            if (e is PostgresException { SqlState: PostgresErrorCodes.InvalidCatalogName or PostgresErrorCodes.UndefinedTable } pg)
                throw new TestDatabaseNotReadyException($"The test database is not ready ({pg.SqlState}: {pg.MessageText}). {FixCommand(DatabaseName, reset: false)}");
        }
        if (Environment.GetEnvironmentVariable("AIBOARD_TEST_REQUIRE_DB") == "1")
            throw new InvalidOperationException("AIBOARD_TEST_REQUIRE_DB=1 but the test database is not usable: " + cause.Message, cause);
    }

    private static void Initialize()
    {
        lock (Gate)
        {
            if (!_configured)
            {
                _configured = true;
                try
                {
                    var explicitConnection = Environment.GetEnvironmentVariable("TASKBOARD_TEST_PG_CONNECTION");
                    _name = ResolveName(
                        Environment.GetEnvironmentVariable("TASKBOARD_TEST_PG_DATABASE"),
                        Environment.GetEnvironmentVariable("TASKBOARD_TEST_ALLOW_LIVE_DB"),
                        explicitConnection);
                    _connectionString = !string.IsNullOrWhiteSpace(explicitConnection)
                        ? explicitConnection
                        : FromPasswordSource(_name);
                }
                catch (Exception ex) { _problem = ToProblem(ex); }
            }

            if (_problem is not null || _verified || DateTime.UtcNow < _retryAfter) return;
            try
            {
                if (CheckReadiness(_connectionString, _name)) _verified = true;
                else _retryAfter = DateTime.UtcNow.AddSeconds(30);
            }
            catch (TestDatabaseException ex) { _problem = ex; }
        }
    }

    /// <summary>
    /// What a failed configuration is kept as. A bad connection string or a missing password file is not an empty connection string
    /// that later looks like "Postgres unreachable"; it is a failure rethrown on every access.
    /// </summary>
    internal static TestDatabaseException ToProblem(Exception ex) =>
        ex as TestDatabaseException ?? new TestDatabaseConfigException("The test database connection could not be built: " + ex.Message);

    internal static string FromPasswordSource(string name)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [DatabaseConnection.ConnectionStringKey] =
                    $"Host=localhost;Port=5432;Database={name};Username=aiboard;Include Error Detail=true",
            })
            .Build();
        return DatabaseConnection.Resolve(config).ConnectionString;
    }

    /// <summary>
    /// True when the database is ready; false when Postgres could not be reached (a quiet skip for the probe). Throws
    /// <see cref="TestDatabaseNotReadyException"/> for everything Postgres itself says: a missing database, no schema, a refused sign-in,
    /// a schema that is not at the newest migration.
    /// </summary>
    internal static bool CheckReadiness(string connectionString, string name)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, Timeout = 5 };
        try
        {
            using var conn = new NpgsqlConnection(builder.ConnectionString);
            conn.Open();
            int? have;
            try
            {
                using var cmd = new NpgsqlCommand(
                    "SELECT max(version::int) FROM flyway_schema_history WHERE success AND version ~ '^[0-9]+$'", conn);
                have = cmd.ExecuteScalar() is int v ? v : null;
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
            {
                throw new TestDatabaseNotReadyException($"Test database '{name}' has no schema. {FixCommand(name, reset: false)}");
            }

            if (VersionProblem(have, NewestMigration(), name) is { } problem)
                throw new TestDatabaseNotReadyException(problem);
            return true;
        }
        catch (TestDatabaseException) { throw; }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InvalidCatalogName)
        {
            throw new TestDatabaseNotReadyException($"Test database '{name}' does not exist. {FixCommand(name, reset: false)}");
        }
        catch (PostgresException ex)
        {
            throw new TestDatabaseNotReadyException($"Postgres refused the test database '{name}' ({ex.SqlState}: {ex.MessageText}). {FixCommand(name, reset: false)}");
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException or NpgsqlException or IOException)
        {
            return false; // unreachable: the probe's own connect fails and skips (or fails under AIBOARD_TEST_REQUIRE_DB=1)
        }
    }

    /// <summary>The highest V{n}__*.sql under db/migrations, found by walking up from the test output; null when not found.</summary>
    internal static int? NewestMigration()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var migrations = Path.Combine(dir.FullName, "db", "migrations");
            if (!Directory.Exists(migrations)) continue;
            int? max = null;
            foreach (var file in Directory.EnumerateFiles(migrations, "V*__*.sql"))
            {
                var m = Regex.Match(Path.GetFileName(file), @"\AV(\d+)__");
                if (m.Success && int.Parse(m.Groups[1].Value) is var n && (max is null || n > max)) max = n;
            }
            return max;
        }
        return null;
    }
}

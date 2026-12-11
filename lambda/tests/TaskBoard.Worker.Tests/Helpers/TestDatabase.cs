using Microsoft.Extensions.Configuration;
using TaskBoard.Board;

namespace TaskBoard.Worker.Tests.Helpers;

/// <summary>
/// The one place tests get a connection string for the docker-compose Postgres. Uses TASKBOARD_TEST_PG_CONNECTION when set
/// (it wins, whole), else the same resolution as the worker: AIBOARD_DB_PASSWORD_FILE, else the owner file
/// ~/.aiboard/db-password. The database password file is the one owner file the tests may read (the Claude token file is not);
/// the owner's database is the only local database. It registers no secret.
/// </summary>
internal static class TestDatabase
{
    private const string Base = "Host=localhost;Port=5432;Database=aiboard;Username=aiboard;Include Error Detail=true";

    public static string ConnectionString { get; } = Build();

    private static string Build()
    {
        var explicitConnection = Environment.GetEnvironmentVariable("TASKBOARD_TEST_PG_CONNECTION");
        if (!string.IsNullOrWhiteSpace(explicitConnection)) return explicitConnection;
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [DatabaseConnection.ConnectionStringKey] = Base })
            .Build();
        return DatabaseConnection.Resolve(config).ConnectionString;
    }
}

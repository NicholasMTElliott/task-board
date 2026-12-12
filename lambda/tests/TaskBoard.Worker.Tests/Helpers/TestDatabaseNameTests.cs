using Npgsql;

namespace TaskBoard.Worker.Tests.Helpers;

/// <summary>P3-5 slice 1: tests never reach the live database by accident.</summary>
public class TestDatabaseNameTests
{
    private const string Conn = "Host=localhost;Port=5432;Username=aiboard;Database=";

    [Fact]
    public void Default_IsTheScratchDatabase() =>
        Assert.Equal("aiboard_test", TestDatabase.ResolveName(null, null, null));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void BlankOverride_IsTheDefault(string blank) =>
        Assert.Equal("aiboard_test", TestDatabase.ResolveName(blank, null, null));

    [Fact]
    public void Override_PicksAnotherScratchDatabase() =>
        Assert.Equal("aiboard_p35", TestDatabase.ResolveName("aiboard_p35", null, null));

    [Theory]
    [InlineData("aiboard")]
    [InlineData("postgres")]
    [InlineData("AIBOARD_X")]
    [InlineData("aiboard-x")]
    [InlineData("aiboard_")]
    [InlineData("aiboard_a;b")]
    public void BadOverrideNames_AreRefused(string name) =>
        Assert.Throws<TestDatabaseConfigException>(() => TestDatabase.ResolveName(name, null, null));

    [Fact]
    public void OverrideLongerThan40_IsRefused() =>
        Assert.Throws<TestDatabaseConfigException>(() => TestDatabase.ResolveName("aiboard_" + new string('a', 41), null, null));

    [Fact]
    public void AllowLive_SelectsTheLiveDatabase() =>
        Assert.Equal("aiboard", TestDatabase.ResolveName(null, "1", null));

    [Fact]
    public void AllowLive_WithAnOverride_Throws() =>
        Assert.Throws<TestDatabaseConfigException>(() => TestDatabase.ResolveName("aiboard_x", "1", null));

    [Theory]
    [InlineData("Host=h;Database=aiboard;Username=u")]
    [InlineData("Host=h;Database=AIBOARD;Username=u")]
    [InlineData("Host=h;Username=u")] // Npgsql would use the user name
    public void ConnectionNamingTheLiveDatabase_IsRefused(string connection) =>
        Assert.Throws<TestDatabaseConfigException>(() => TestDatabase.ResolveName(null, null, connection));

    [Fact]
    public void ConnectionNamingTheLiveDatabase_IsAllowedOnPurpose() =>
        Assert.Equal("aiboard", TestDatabase.ResolveName(null, "1", "Host=h;Database=aiboard;Username=u"));

    [Fact]
    public void ConnectionNamingAScratchDatabase_Wins() =>
        Assert.Equal("aiboard_other", TestDatabase.ResolveName("aiboard_x", null, "Host=h;Database=aiboard_other;Username=u"));

    /// <summary>A reachable Postgres without the database fails with the test-db.ps1 message, never a skip.</summary>
    [Fact]
    public void MissingDatabase_IsNotReady_WithTheFix()
    {
        var name = "aiboard_missing_" + Guid.NewGuid().ToString("N")[..8];
        var connection = TestDatabase.FromPasswordSource(name);
        try
        {
            using var probe = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connection) { Database = "postgres", Pooling = false, Timeout = 5 }.ConnectionString);
            probe.Open();
        }
        catch (Exception e) when (e is NpgsqlException or System.Net.Sockets.SocketException)
        {
            TestDb.FailIfRequired(e);
            return; // Postgres unreachable: nothing to prove
        }

        var ex = Assert.Throws<TestDatabaseNotReadyException>(() => TestDatabase.CheckReadiness(connection, name));
        Assert.Contains($"'{name}' does not exist", ex.Message);
        Assert.Contains($"pwsh scripts/test-db.ps1 -Name {name}", ex.Message);
    }

    [Fact]
    public void FailIfRequired_RethrowsReadinessErrors_EvenWhenNotRequired()
    {
        var inner = new TestDatabaseNotReadyException("db missing");
        var wrapped = new InvalidOperationException("outer", inner);
        Assert.Throws<TestDatabaseException>(() => TestDatabase.FailIfRequired(wrapped));
    }

    /// <summary>The connection every DB test really uses names the database the environment resolves to (aiboard_test with no variables set).</summary>
    [Fact]
    public void TheConnectionInUse_NamesTheResolvedDatabase()
    {
        string actual;
        try { actual = new NpgsqlConnectionStringBuilder(TestDatabase.ConnectionString).Database!; }
        catch (TestDatabaseException) { return; } // a refused or missing database: the other tests and every probe report it
        var expected = TestDatabase.ResolveName(
            Environment.GetEnvironmentVariable("TASKBOARD_TEST_PG_DATABASE"),
            Environment.GetEnvironmentVariable("TASKBOARD_TEST_ALLOW_LIVE_DB"),
            Environment.GetEnvironmentVariable("TASKBOARD_TEST_PG_CONNECTION"));
        Assert.Equal(expected, actual);
        Assert.Equal(expected, TestDatabase.DatabaseName);
        if (Environment.GetEnvironmentVariable("TASKBOARD_TEST_PG_DATABASE") is null or ""
            && Environment.GetEnvironmentVariable("TASKBOARD_TEST_ALLOW_LIVE_DB") is null or ""
            && Environment.GetEnvironmentVariable("TASKBOARD_TEST_PG_CONNECTION") is null or "")
            Assert.Equal("aiboard_test", actual);
    }

    [Fact]
    public void NewestMigration_IsFound() =>
        Assert.True(TestDatabase.NewestMigration() >= 41);
}

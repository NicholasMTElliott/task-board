using Microsoft.Extensions.Configuration;
using Npgsql;
using TaskBoard.Board;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Tests.Configuration;

public sealed class DatabaseConnectionTests : IDisposable
{
    private const string Base = "Host=localhost;Port=5432;Database=aiboard;Username=aiboard";
    private const string Secret = "aB3_xY9-kLmN0pQrStUvWxYz12345678abcdefghijk"; // 43 characters; a test value, not a real password

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aiboard-dbpw-" + Guid.NewGuid().ToString("N"));

    public DatabaseConnectionTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string WriteFile(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string WriteSecret(string name = "pw") => WriteFile(name, System.Text.Encoding.ASCII.GetBytes(Secret));

    private static IConfiguration Config(params (string Key, string Value)[] values)
    {
        var map = new Dictionary<string, string?> { [DatabaseConnection.ConnectionStringKey] = Base };
        foreach (var (key, value) in values) map[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(map).Build();
    }

    private static string? NoEnv(string _) => null;

    private static string PasswordOf(ResolvedDatabase r) => new NpgsqlConnectionStringBuilder(r.ConnectionString).Password!;

    [Fact]
    public void PasswordInTheConnectionString_Wins_AndNoFileIsRead()
    {
        var file = WriteSecret();
        var called = false;
        var r = DatabaseConnection.Resolve(
            Config((DatabaseConnection.ConnectionStringKey, Base + ";Password=explicit-pw"), (DatabaseConnection.PasswordFileKey, file)),
            onSecret: _ => called = true, environment: NoEnv);
        Assert.Equal(DatabasePasswordSource.ConnectionString, r.Source);
        Assert.Equal("explicit-pw", PasswordOf(r));
        Assert.False(called);
    }

    [Fact]
    public void PasswordFileKey_IsRead_AndReportedToOnSecret()
    {
        var file = WriteSecret();
        string? seen = null;
        var r = DatabaseConnection.Resolve(Config((DatabaseConnection.PasswordFileKey, file)), onSecret: s => seen = s, environment: NoEnv);
        Assert.Equal(DatabasePasswordSource.PasswordFile, r.Source);
        Assert.Equal(Secret, PasswordOf(r));
        Assert.Equal(Secret, seen);
        Assert.Equal(Path.GetFullPath(file), r.PasswordFile);
    }

    [Fact]
    public void EnvironmentVariable_IsUsed_WhenNoKeyIsSet()
    {
        var file = WriteSecret();
        var r = DatabaseConnection.Resolve(Config(), environment: n => n == DatabaseConnection.FileVariable ? file : null);
        Assert.Equal(DatabasePasswordSource.EnvironmentFile, r.Source);
        Assert.Equal(Secret, PasswordOf(r));
    }

    [Fact]
    public void FileVariable_InConfiguration_IsUsed()
    {
        var file = WriteSecret();
        var r = DatabaseConnection.Resolve(Config((DatabaseConnection.FileVariable, file)), environment: NoEnv);
        Assert.Equal(DatabasePasswordSource.EnvironmentFile, r.Source);
    }

    [Fact]
    public void Order_KeyBeatsVariable_VariableBeatsOwnerFile()
    {
        var key = WriteSecret("key");
        var other = WriteFile("other", System.Text.Encoding.ASCII.GetBytes(new string('z', 43)));
        var owner = WriteFile("owner", System.Text.Encoding.ASCII.GetBytes(new string('y', 43)));

        var r1 = DatabaseConnection.Resolve(Config((DatabaseConnection.PasswordFileKey, key)), owner, environment: n => other);
        Assert.Equal(DatabasePasswordSource.PasswordFile, r1.Source);
        Assert.Equal(Secret, PasswordOf(r1));

        var r2 = DatabaseConnection.Resolve(Config(), owner, environment: n => other);
        Assert.Equal(DatabasePasswordSource.EnvironmentFile, r2.Source);
        Assert.Equal(new string('z', 43), PasswordOf(r2));

        var r3 = DatabaseConnection.Resolve(Config(), owner, environment: NoEnv);
        Assert.Equal(DatabasePasswordSource.OwnerFile, r3.Source);
        Assert.Equal(new string('y', 43), PasswordOf(r3));
    }

    [Fact]
    public void MissingOwnerFile_MeansNone_AndNoSecret()
    {
        var called = false;
        var r = DatabaseConnection.Resolve(Config(), Path.Combine(_dir, "nope"), s => called = true, NoEnv);
        Assert.Equal(DatabasePasswordSource.None, r.Source);
        Assert.True(string.IsNullOrEmpty(new NpgsqlConnectionStringBuilder(r.ConnectionString).Password));
        Assert.False(called);
    }

    [Fact]
    public void ANamedFileThatIsMissing_IsAnError_NamingThePath()
    {
        var path = Path.Combine(_dir, "missing");
        var e = Assert.Throws<DatabasePasswordException>(() =>
            DatabaseConnection.Resolve(Config((DatabaseConnection.PasswordFileKey, path)), environment: NoEnv));
        Assert.Contains(path, e.Message);
    }

    public static TheoryData<string, byte[]> BadFiles => new()
    {
        { "empty", [] },
        { "bom", [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.ASCII.GetBytes(Secret)] },
        { "newline", System.Text.Encoding.ASCII.GetBytes(Secret + "\n") },
        { "crlf", System.Text.Encoding.ASCII.GetBytes(Secret + "\r\n") },
        { "short", System.Text.Encoding.ASCII.GetBytes(Secret[..40]) },
        { "long", System.Text.Encoding.ASCII.GetBytes(Secret + "ab") },
        { "badchar", System.Text.Encoding.ASCII.GetBytes(Secret[..42] + "!") },
        { "utf16", System.Text.Encoding.Unicode.GetPreamble().Concat(System.Text.Encoding.Unicode.GetBytes(Secret)).ToArray() },
    };

    [Theory]
    [MemberData(nameof(BadFiles))]
    public void ABadFile_IsAnError_NamingThePath_NeverTheValue(string name, byte[] bytes)
    {
        var path = WriteFile(name, bytes);
        var called = false;
        var e = Assert.Throws<DatabasePasswordException>(() =>
            DatabaseConnection.Resolve(Config((DatabaseConnection.PasswordFileKey, path)), onSecret: _ => called = true, environment: NoEnv));
        Assert.Contains(path, e.Message);
        Assert.DoesNotContain(Secret, e.Message);
        Assert.DoesNotContain(Secret, e.ToString());
        Assert.False(called);
    }

    [Fact]
    public void ADirectory_IsAnError()
    {
        var dir = Path.Combine(_dir, "folder");
        Directory.CreateDirectory(dir);
        var e = Assert.Throws<DatabasePasswordException>(() =>
            DatabaseConnection.Resolve(Config((DatabaseConnection.PasswordFileKey, dir)), environment: NoEnv));
        Assert.Contains("folder", e.Message);
        // The default path being a folder is refused too (Docker creates one at a missing bind source).
        Assert.Throws<DatabasePasswordException>(() => DatabaseConnection.Resolve(Config(), dir, environment: NoEnv));
    }

    [Fact]
    public void MissingConnectionString_IsAnError()
    {
        var empty = new ConfigurationBuilder().Build();
        Assert.Throws<InvalidOperationException>(() => DatabaseConnection.Resolve(empty, environment: NoEnv));
    }

    private static PostgresException Pg(string state) => new("x", "ERROR", "ERROR", state);

    [Theory]
    [InlineData("28P01")]
    [InlineData("28000")]
    public void Describe_MapsSignInFailures_BySource(string state)
    {
        var file = new ResolvedDatabase("c", DatabasePasswordSource.OwnerFile, "/some/db-password");
        Assert.Contains("/some/db-password", file.Describe(Pg(state)));
        Assert.Contains("db-password.ps1 status", file.Describe(Pg(state)));
        Assert.Contains("Remove 'Password='", new ResolvedDatabase("c", DatabasePasswordSource.ConnectionString, null).Describe(Pg(state)));
        Assert.Contains("PGPASSWORD", new ResolvedDatabase("c", DatabasePasswordSource.None, null).Describe(Pg(state)));
    }

    [Fact]
    public void Describe_MapsNoPassword_AndIgnoresOtherErrors()
    {
        var r = new ResolvedDatabase("c", DatabasePasswordSource.None, null);
        var noPassword = new NpgsqlException("No password has been provided but the backend requires one (in SASL/SCRAM-SHA-256)");
        Assert.Contains("db-password.ps1 ensure", r.Describe(new InvalidOperationException("outer", noPassword)));
        Assert.Null(r.Describe(Pg("42P01")));
        Assert.Null(r.Describe(new TimeoutException()));
    }

    [Fact]
    public void StartupValidator_RefusesAMountOfTheFolderOfDatabasePasswordFile()
    {
        var folder = Path.Combine(_dir, "secrets");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DbBoard:Project"] = "p",
            ["Database:ConnectionString"] = Base,
            ["Database:PasswordFile"] = Path.Combine(folder, "db-password"),
            ["DockerAgents:Claude:AdditionalMounts:x:HostPath"] = folder,
            ["DockerAgents:Claude:AdditionalMounts:x:ContainerPath"] = "/mnt/x",
            ["DockerAgents:Claude:AdditionalMounts:x:ReadOnly"] = "true",
        }).Build();
        var findings = TaskBoard.Worker.Configuration.StartupConfigValidator.Validate(config);
        Assert.Contains(findings, f => f.Message.Contains("AdditionalMounts", StringComparison.Ordinal) && f.Message.Contains("must not see", StringComparison.Ordinal));
    }

    [Fact]
    public void MountGuard_RefusesTheFolderOfAPasswordFileKeptElsewhere()
    {
        var inside = Path.Combine(_dir, "secrets");
        var file = Path.Combine(inside, "db-password");
        Assert.NotNull(AgentRunProfile.MountProblem(inside, "/mnt/x", true, userProfile: Path.Combine(_dir, "home"), dbPasswordFile: file));
        Assert.NotNull(AgentRunProfile.MountProblem(Path.Combine(inside, "sub"), "/mnt/x", true, userProfile: Path.Combine(_dir, "home"), dbPasswordFile: file));
        Assert.Null(AgentRunProfile.MountProblem(Path.Combine(_dir, "elsewhere"), "/mnt/x", true, userProfile: Path.Combine(_dir, "home"), dbPasswordFile: file));
    }
}

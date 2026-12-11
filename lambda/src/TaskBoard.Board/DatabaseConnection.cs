using System.Text;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace TaskBoard.Board;

/// <summary>Where the database password came from.</summary>
public enum DatabasePasswordSource
{
    /// <summary>No password was supplied here; Npgsql's own PGPASSWORD and passfile rules apply.</summary>
    None,
    /// <summary>A <c>Password=</c> in <c>Database:ConnectionString</c>.</summary>
    ConnectionString,
    /// <summary><c>Database:PasswordFile</c>.</summary>
    PasswordFile,
    /// <summary>The <c>AIBOARD_DB_PASSWORD_FILE</c> variable.</summary>
    EnvironmentFile,
    /// <summary>The default owner file, <c>~/.aiboard/db-password</c>.</summary>
    OwnerFile,
}

/// <summary>A connection string with the password applied, and where the password came from. Never carries the value apart from inside <see cref="ConnectionString"/>.</summary>
public sealed record ResolvedDatabase(string ConnectionString, DatabasePasswordSource Source, string? PasswordFile)
{
    /// <summary>Plain-language text for the sign-in failures an operator can fix; null for any other error. Never includes the password.</summary>
    public string? Describe(Exception error)
    {
        for (var e = error; e is not null; e = e.InnerException)
        {
            if (e is PostgresException { SqlState: "28P01" or "28000" })
            {
                return Source switch
                {
                    DatabasePasswordSource.ConnectionString =>
                        $"The database refused the password. Remove 'Password=' from Database:ConnectionString; the password comes from {DatabaseConnection.DescribeDefaultFile()}.",
                    DatabasePasswordSource.None =>
                        "The database refused the password. PGPASSWORD or a pgpass file supplied a wrong password.",
                    _ => $"The database refused the password: '{PasswordFile}' and the database disagree. Run `pwsh scripts/db-password.ps1 status`.",
                };
            }
            if (e.Message.Contains("No password has been provided", StringComparison.Ordinal))
                return "No database password. Run `pwsh scripts/db-password.ps1 ensure`.";
        }
        return null;
    }
}

/// <summary>A password file that cannot be used. The message names the file and the rule, never the content.</summary>
public sealed class DatabasePasswordException(string message) : InvalidOperationException(message);

/// <summary>
/// Builds the Postgres connection string for the worker, the API and the tests, with the password taken from a file.
/// Nothing in git holds a usable password. See docs/WebBoard.md, "Database password".
/// </summary>
public static class DatabaseConnection
{
    public const string FileVariable = "AIBOARD_DB_PASSWORD_FILE";
    public const string PasswordFileKey = "Database:PasswordFile";
    public const string ConnectionStringKey = "Database:ConnectionString";
    private const int PasswordLength = 43;
    private const int MaxFileBytes = 256;

    /// <summary>The owner file: <c>~/.aiboard/db-password</c>.</summary>
    public static string DefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aiboard", "db-password");

    internal static string DescribeDefaultFile() =>
        $"'{FirstNonBlank(Environment.GetEnvironmentVariable(FileVariable)) ?? DefaultPath()}'";

    /// <summary>
    /// Source order: a <c>Password</c> in <c>Database:ConnectionString</c>, then <c>Database:PasswordFile</c>, then
    /// <c>AIBOARD_DB_PASSWORD_FILE</c> (configuration, else the process environment), then the default owner file when it
    /// exists, else nothing (Npgsql's PGPASSWORD / passfile rules). A named file that is missing or malformed is an error.
    /// </summary>
    /// <param name="defaultPathOverride">Replaces the owner file path (tests).</param>
    /// <param name="onSecret">Called with the password when it was read from a file (the worker registers it with its redactor).</param>
    /// <param name="environment">Replaces the process environment lookup (tests).</param>
    public static ResolvedDatabase Resolve(IConfiguration configuration, string? defaultPathOverride = null, Action<string>? onSecret = null,
        Func<string, string?>? environment = null)
    {
        environment ??= Environment.GetEnvironmentVariable;
        var raw = configuration[ConnectionStringKey];
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException($"{ConnectionStringKey} is required.");
        var builder = new NpgsqlConnectionStringBuilder(raw);
        if (!string.IsNullOrEmpty(builder.Password))
            return new ResolvedDatabase(builder.ConnectionString, DatabasePasswordSource.ConnectionString, null);

        string? path;
        DatabasePasswordSource source;
        var optional = false;
        if (!string.IsNullOrWhiteSpace(configuration[PasswordFileKey]))
        {
            path = configuration[PasswordFileKey];
            source = DatabasePasswordSource.PasswordFile;
        }
        else if (FirstNonBlank(configuration[FileVariable], environment(FileVariable)) is { } fromEnv)
        {
            path = fromEnv;
            source = DatabasePasswordSource.EnvironmentFile;
        }
        else
        {
            path = defaultPathOverride ?? DefaultPath();
            source = DatabasePasswordSource.OwnerFile;
            optional = true;
        }

        path = Path.GetFullPath(path!);
        if (optional && !Directory.Exists(path) && !File.Exists(path))
            return new ResolvedDatabase(builder.ConnectionString, DatabasePasswordSource.None, null);

        var password = ReadPassword(path);
        onSecret?.Invoke(password);
        builder.Password = password;
        return new ResolvedDatabase(builder.ConnectionString, source, path);
    }

    private static string? FirstNonBlank(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    /// <summary>Reads and checks a password file. Errors name the file and the rule, never the content.</summary>
    public static string ReadPassword(string path)
    {
        if (Directory.Exists(path))
            throw new DatabasePasswordException($"The database password file '{path}' is a folder, not a file. Remove it and run `pwsh scripts/db-password.ps1 ensure`.");
        if (!File.Exists(path))
            throw new DatabasePasswordException($"The database password file '{path}' does not exist. Run `pwsh scripts/db-password.ps1 ensure`.");

        byte[] bytes;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var buffer = new byte[MaxFileBytes + 1];
            var n = fs.Read(buffer, 0, buffer.Length);
            bytes = buffer[..n];
        }

        string? problem = null;
        if (bytes.Length == 0) problem = "is empty";
        else if (bytes.Length > MaxFileBytes) problem = $"is longer than {MaxFileBytes} bytes";
        else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
                 || bytes.Length >= 2 && (bytes[0] == 0xFF && bytes[1] == 0xFE || bytes[0] == 0xFE && bytes[1] == 0xFF))
            problem = "starts with a byte-order mark";
        else if (Array.IndexOf(bytes, (byte)'\r') >= 0 || Array.IndexOf(bytes, (byte)'\n') >= 0)
            problem = "contains a line break";
        else if (bytes.Contains((byte)0)) problem = "contains NUL bytes";
        else if (bytes.Length != PasswordLength || !bytes.All(IsAllowed))
            problem = $"is not {PasswordLength} characters of A-Z a-z 0-9 - _ (it has {bytes.Length} bytes)";

        if (problem is not null)
            throw new DatabasePasswordException(
                $"The database password file '{path}' {problem}. Write it with [IO.File]::WriteAllText (no BOM, no newline), or run `pwsh scripts/db-password.ps1 ensure -Reset`.");
        return Encoding.ASCII.GetString(bytes);
    }

    private static bool IsAllowed(byte b) => b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'_';
}

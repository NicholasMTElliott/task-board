using System.Security.Cryptography;
using System.Text;

namespace TaskBoard.Worker.Clients;

/// <summary>
/// Identifies the tenant (project/board) this worker process is operating against.
/// Format: "{provider}:{provider-specific-identifier}", e.g. "db:myproject".
/// Stored on every per-tenant DB row and used to scope queries.
/// </summary>
public interface ITenantIdentifier
{
    /// <summary>Full canonical tenant string, e.g. "db:myproject".</summary>
    string Value { get; }

    /// <summary>Provider prefix; always "db".</summary>
    string Provider { get; }

    /// <summary>
    /// Stable 8-char hex hash of <see cref="Value"/>. Used in places where the
    /// full tenant string is too long or character-restricted (Docker container
    /// names).
    /// </summary>
    string ShortHash { get; }
}

internal sealed class TenantIdentifier : ITenantIdentifier
{
    public TenantIdentifier(string provider, string identifier)
    {
        if (string.IsNullOrWhiteSpace(provider))
            throw new ArgumentException("Tenant provider must be non-empty.", nameof(provider));
        if (string.IsNullOrWhiteSpace(identifier))
            throw new ArgumentException("Tenant identifier must be non-empty.", nameof(identifier));

        Provider = provider;
        Value = $"{provider}:{identifier}";
        ShortHash = ComputeShortHash(Value);
    }

    public string Value { get; }
    public string Provider { get; }
    public string ShortHash { get; }

    private static string ComputeShortHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        var sb = new StringBuilder(8);
        for (var i = 0; i < 4; i++)
            sb.Append(bytes[i].ToString("x2"));
        return sb.ToString();
    }
}

/// <summary>
/// Resolves an <see cref="ITenantIdentifier"/> from the merged configuration.
/// Throws on missing/invalid config — callers should let this propagate so the
/// process fails fast at startup rather than writing untenanted rows.
/// </summary>
public static class TenantIdentifierFactory
{
    public static ITenantIdentifier Create(DbBoardOptions? dbBoardOptions)
    {
        if (dbBoardOptions is null || string.IsNullOrWhiteSpace(dbBoardOptions.Project))
            throw Missing("the DB board", ["DbBoard:Project"]);
        return new TenantIdentifier("db", dbBoardOptions.Project);
    }

    private static InvalidOperationException Missing(string context, IReadOnlyList<string> keys) =>
        new($"Tenant identifier cannot be resolved: {context} but required config " +
            $"{(keys.Count == 1 ? $"key '{keys[0]}' is" : $"keys [{string.Join(", ", keys)}] are")} " +
            "missing or empty. Set in appsettings.json, .aiboard/appsettings.json, an env var, or a CLI flag.");
}

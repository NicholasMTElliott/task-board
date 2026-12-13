namespace TaskBoard.Board.Resources;

/// <summary>
/// Leases on named resources in the database (V46, P4-4). Judged by the database clock only; nothing here reads or writes a card
/// claim column. A lease never authorises a takeover and a registry state never frees one.
/// </summary>
public interface IResourceStore
{
    /// <summary>Writes the worker's resources. An explicit capacity overwrites; a default only creates the row (M4).</summary>
    Task<IReadOnlyList<ResourceUpsertResult>> UpsertAsync(IReadOnlyList<ResourceDef> defs, string updatedBy, CancellationToken ct);

    /// <summary>
    /// All or nothing: one lease per name, or none and the first blocker. Needs the card's live claim (else
    /// <see cref="TaskBoard.Board.Claims.ClaimLostException"/>). A name with no <c>resource</c> row is an <see cref="InvalidOperationException"/>.
    /// </summary>
    Task<AcquireResult> TryAcquireAsync(IReadOnlyList<string> names, LeaseOwner owner, TimeSpan ttl, CancellationToken ct);

    /// <summary>
    /// Extends the leases among <paramref name="leases"/> that are still live, belong to the presented holder AND whose card still holds
    /// its claim (a plain read, no lock), and returns the ids it renewed. Never revives an expired lease, and a worker that lost its
    /// card claim cannot keep a slot by renewing.
    /// </summary>
    Task<IReadOnlyList<Guid>> RenewAsync(IReadOnlyList<LeaseHandle> leases, TimeSpan ttl, CancellationToken ct);

    /// <summary>Deletes the leases that match the presented holder (also after the card claim ran out, so cleanup always works). Idempotent.</summary>
    Task ReleaseAsync(IReadOnlyList<LeaseHandle> leases, CancellationToken ct);

    /// <summary>Counts per name for <paramref name="host"/>, without locks. Names with no row are left out.</summary>
    Task<IReadOnlyList<ResourceUsage>> PeekAsync(IReadOnlyList<string> names, string host, CancellationToken ct);

    /// <summary>Removes leases and outside-use marks that ran out more than an hour ago. Not needed for correctness.</summary>
    Task<int> CleanupAsync(CancellationToken ct);

    /// <summary>Marks <paramref name="resourceKey"/> as in use outside the board until <paramref name="duration"/> from now (database clock).</summary>
    Task SetExternalAsync(string resourceKey, TimeSpan duration, string reason, string? detail, string updatedBy, CancellationToken ct);

    /// <summary>Removes the outside-use mark.</summary>
    Task ClearExternalAsync(string resourceKey, CancellationToken ct);
}

/// <summary>Key helpers shared by the store and its callers.</summary>
public static class ResourceKeys
{
    public const string ScopeGlobal = "global";
    public const string ScopeHost = "host";

    /// <summary>
    /// The key leases of a resource count under, unambiguous whatever characters a label or a host name holds:
    /// <c>g|{name}</c> for a global resource, <c>h|{UTF-8 byte length of name}|{name}|{host}</c> for a per-host one. Built the same in
    /// SQL (<c>octet_length</c>) where a query has to.
    /// </summary>
    public static string For(string name, string scope, string host) =>
        scope == ScopeHost
            ? $"h|{System.Text.Encoding.UTF8.GetByteCount(name).ToString(System.Globalization.CultureInfo.InvariantCulture)}|{name}|{host}"
            : "g|" + name;

    /// <summary>The name and host of a per-host key, or null for any other key.</summary>
    public static (string Name, string Host)? TryParseHost(string key)
    {
        if (!key.StartsWith("h|", StringComparison.Ordinal)) return null;
        var second = key.IndexOf('|', 2);
        if (second < 0 || !int.TryParse(key.AsSpan(2, second - 2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var length))
            return null;
        var bytes = System.Text.Encoding.UTF8.GetBytes(key[(second + 1)..]);
        if (length < 0 || bytes.Length < length + 1 || bytes[length] != (byte)'|') return null;
        return (System.Text.Encoding.UTF8.GetString(bytes, 0, length), System.Text.Encoding.UTF8.GetString(bytes, length + 1, bytes.Length - length - 1));
    }
}

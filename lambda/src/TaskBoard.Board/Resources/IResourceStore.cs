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

    /// <summary>Extends the live leases among <paramref name="leaseIds"/> and returns the ids it renewed. Never revives an expired lease.</summary>
    Task<IReadOnlyList<Guid>> RenewAsync(IReadOnlyList<Guid> leaseIds, TimeSpan ttl, CancellationToken ct);

    /// <summary>Deletes the leases. Idempotent.</summary>
    Task ReleaseAsync(IReadOnlyList<Guid> leaseIds, CancellationToken ct);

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

    /// <summary>The key leases of a resource count under: the name, or <c>name@host</c> for host scope.</summary>
    public static string For(string name, string scope, string host) =>
        scope == ScopeHost ? name + "@" + host : name;
}

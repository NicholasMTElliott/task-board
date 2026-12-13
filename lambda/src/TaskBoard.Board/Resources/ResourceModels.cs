namespace TaskBoard.Board.Resources;

/// <summary>What a worker declares at startup (P4-4). <see cref="CapacityIsExplicit"/> = the owner set it in <c>Resources:*</c>: only then does it overwrite the stored capacity (M4).</summary>
public sealed record ResourceDef(
    string Name, string Kind, string Scope, int Capacity, IReadOnlyList<string> Providers, bool CapacityIsExplicit);

/// <summary>What <see cref="IResourceStore.UpsertAsync"/> found: set when an existing row had another capacity.</summary>
public sealed record ResourceUpsertResult(string Name, int? PreviousCapacity, string? PreviousWriter, bool CapacityChanged);

/// <summary>The first resource that stopped an acquire: full (<see cref="Held"/> of <see cref="Capacity"/>) or held from outside the board.</summary>
public sealed record ResourceBlock(
    string Resource, int Held, int Capacity, bool External, string? ExternalReason, string? ExternalDetail);

/// <summary>
/// One lease and the credential of the acquisition that took it. Renew and release need both: knowing a lease id is not enough to
/// keep or free someone else's slot.
/// </summary>
public sealed record LeaseHandle(Guid Id, string Holder);

/// <summary>Either every lease was taken (<see cref="Leases"/>, in the order of the names asked for) or nothing was, with the blocker.</summary>
public sealed record AcquireResult(IReadOnlyList<LeaseHandle> Leases, ResourceBlock? Blocked)
{
    public bool Acquired => Blocked is null;
    public IReadOnlyList<Guid> LeaseIds => Leases.Select(l => l.Id).ToList();
    public static AcquireResult Taken(IReadOnlyList<LeaseHandle> leases) => new(leases, null);
    public static AcquireResult Full(ResourceBlock block) => new([], block);
}

/// <summary>Counts for one resource on one host (no locks taken).</summary>
public sealed record ResourceUsage(
    string Name, string Kind, string Scope, int Capacity, int Held, bool External, string? ExternalReason, string? ExternalDetail);

/// <summary>The card claim a lease is taken under: a stale or missing claim cannot take a slot.</summary>
public sealed record LeaseOwner(
    string ProjectId, long CardId, string ClaimToken, Guid? WorkerId, string Host);

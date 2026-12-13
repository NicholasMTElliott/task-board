using TaskBoard.Board.Quota;

namespace TaskBoard.Board.Resources;

/// <summary>
/// Which resources a provider needs, from its key and the account labels alone (P4-4). The worker's config can bind more (the
/// deprecated <c>ResourcePool</c> alias); the card's wait line and the selection gate use this one mapping so the page and the
/// worker agree.
/// </summary>
public static class ResourceMapping
{
    public const string LocalLlm = "local-llm";
    public const string Gpu = "gpu";
    public const string QwenProvider = "docker-claude-qwen";

    /// <summary>The capability a worker advertises when it takes resource leases (P4-4): only such a worker is held by a full slot, so the
    /// board judges a card's resource wait by it. A stub worker, and an older build, do not advertise it.</summary>
    public const string LeasesFlag = "resource-leases";

    public static IReadOnlyList<string> For(string? provider, QuotaAccounts accounts)
    {
        if (string.Equals(provider?.Trim(), QwenProvider, StringComparison.OrdinalIgnoreCase)) return [LocalLlm];
        return QuotaFamily.Of(provider) is { } family ? [accounts.For(family)] : [];
    }

    /// <summary>True for the resources whose leases wait for the GPU to be free of outside use.</summary>
    public static bool IsGpuGated(string name) => name is LocalLlm or Gpu;

    /// <summary>The word the owner reads inside a sentence: "Claude", "Codex", "the local model", "the GPU". A login is told apart by its account label.</summary>
    public static string Display(string name, QuotaAccounts? accounts = null) =>
        name == LocalLlm ? "the local model"
        : name == Gpu ? "the GPU"
        : Login(name, accounts) ?? name;

    /// <summary>The same as a heading: "Claude", "Codex", "Local model", "GPU".</summary>
    public static string Title(string name, QuotaAccounts? accounts = null) =>
        name == LocalLlm ? "Local model" : name == Gpu ? "GPU" : Login(name, accounts) ?? name;

    private static string? Login(string name, QuotaAccounts? accounts)
    {
        var a = accounts ?? new QuotaAccounts();
        if (name == a.For(QuotaFamily.Claude)) return QuotaFamily.Display(QuotaFamily.Claude);
        if (name == a.For(QuotaFamily.Codex)) return QuotaFamily.Display(QuotaFamily.Codex);
        return null;
    }
}

/// <summary>
/// The one rule that says a card waits for a resource (P4-4, M2): only the FIRST executor call of the card's state counts (later
/// calls wait inside the run). <paramref name="firstCallProviders"/> are the alternatives that first call may run on (one provider
/// for a plain step, the candidates of the first slot otherwise). The card is held only when EVERY alternative needs a resource
/// that is full or in use outside the board; an alternative that needs none (a stub, a provider with no cap) means never held.
/// Pure; the worker's gate and the API's <c>card.wait</c> both call it.
/// </summary>
public static class ResourceWait
{
    public static ResourceBlock? Evaluate(
        IReadOnlyList<string?> firstCallProviders, Func<string?, IReadOnlyList<string>> namesFor,
        IReadOnlyDictionary<string, ResourceUsage> usage)
    {
        if (firstCallProviders.Count == 0) return null;
        ResourceBlock? first = null;
        foreach (var provider in firstCallProviders)
        {
            var names = namesFor(provider);
            ResourceBlock? blocked = null;
            foreach (var name in names)
            {
                if (!usage.TryGetValue(name, out var u)) continue;
                if (u.External || u.Held >= u.Capacity)
                {
                    blocked = new ResourceBlock(name, u.Held, u.Capacity, u.External, u.ExternalReason, u.ExternalDetail);
                    break;
                }
            }
            if (blocked is null) return null; // this alternative can start now
            first ??= blocked;
        }
        return first;
    }

    /// <summary>The plain-words line for logs and the card: "Claude slots are full (2 of 2 in use)".</summary>
    public static string Describe(ResourceBlock b, QuotaAccounts? accounts = null) =>
        b.External
            ? $"{ResourceMapping.Display(b.Resource, accounts)} is in use outside the board"
            : $"{ResourceMapping.Display(b.Resource, accounts)} slots are full ({b.Held} of {b.Capacity} in use)";
}

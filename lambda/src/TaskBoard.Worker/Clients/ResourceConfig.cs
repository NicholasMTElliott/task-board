using System.Globalization;
using TaskBoard.Board.Quota;
using TaskBoard.Board.Resources;

namespace TaskBoard.Worker.Clients;

/// <summary>What the worker resolved from <c>Resources:*</c> (and the legacy <c>ResourcePool</c> alias).</summary>
public sealed record ResourcePlan(
    IReadOnlyList<ResourceDef> Defs,
    IReadOnlyDictionary<string, IReadOnlyList<string>> ByProvider,
    string Host,
    TimeSpan FirstWait,
    int GpuBusyPercent)
{
    /// <summary>Resource names a provider needs, in name order; empty for a provider with none (the stub key, a role-less default).</summary>
    public IReadOnlyList<string> For(string provider) =>
        ByProvider.TryGetValue(provider, out var names) ? names : [];
}

/// <summary>
/// The <c>Resources</c> config section (P4-4): caps for the Claude login, the Codex login, the local model and the GPU. Every
/// capacity is configurable (1 to 64); defaults are Claude 2, Codex 1 per login, local model 1, GPU 1. Read by the worker only, from its own
/// config (a repo-tracked <c>.aiboard/appsettings.json</c> cannot set it: <see cref="TaskBoard.Worker.Configuration.ConfigLayerGuard"/>).
/// </summary>
public static class ResourceConfig
{
    public const string SectionName = "Resources";
    public const string LocalLlm = "local-llm";
    public const string Gpu = "gpu";

    public const int DefaultClaude = 2;
    public const int DefaultCodex = 1;
    public const int DefaultLocalLlm = 1;
    public const int DefaultGpu = 1;
    public const int DefaultWaitSeconds = 30;
    public const int DefaultBusyUtilizationPercent = 25;
    public const int MinCapacity = 1;
    public const int MaxCapacity = 64;

    /// <summary>The provider that needs the local model.</summary>
    public const string QwenProvider = "docker-claude-qwen";

    /// <summary>
    /// Whether this process takes resource leases at all (M5): only an agent or polling process running a REAL Docker executor. The
    /// stub executor takes none and is never held by them, so a development worker cannot use up or wait on the real slots.
    /// </summary>
    public static bool TakesLeases(string? mode, bool dockerMode) =>
        dockerMode && mode?.ToLowerInvariant() is "agent" or "polling";

    /// <summary>The host name used in per-host lease keys: <c>Worker:Host</c>, else the machine name.</summary>
    public static string Host(IConfiguration config) =>
        config["Worker:Host"] is { } h && !string.IsNullOrWhiteSpace(h) ? h.Trim() : Environment.MachineName;

    /// <summary>Parses an int setting; null when absent or not a plain integer (the startup validator reports those).</summary>
    public static int? Int(IConfiguration config, string key) =>
        int.TryParse(config[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>
    /// The capacity each provider key runs under, from config alone (no workflow needed): both Claude keys share the Claude cap,
    /// Codex has its own, the local model's slot is the Qwen provider's. Used by the workflow audit.
    /// </summary>
    public static IReadOnlyDictionary<string, int> ProviderCapacities(IConfiguration config)
    {
        int Cap(string key, int fallback, string? legacyPool = null)
        {
            if (Int(config, $"{SectionName}:{key}:Capacity") is { } v && v is >= MinCapacity and <= MaxCapacity) return v;
            if (legacyPool is not null && Int(config, $"ResourcePool:Pools:{legacyPool}:MaxConcurrent") is { } l && l >= MinCapacity)
                return Math.Min(l, MaxCapacity);
            return fallback;
        }
        var claude = Cap("Claude", DefaultClaude);
        return new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-cli"] = claude,
            ["docker-claude-cli"] = claude,
            ["docker-codex"] = Cap("Codex", DefaultCodex),
            [QwenProvider] = Cap("LocalLlm", DefaultLocalLlm, LocalLlm),
        };
    }

    public static ResourcePlan Resolve(IConfiguration config, QuotaAccounts accounts, IEnumerable<string> referencedProviders)
    {
        var referenced = referencedProviders.Select(p => p.Trim().ToLowerInvariant()).ToHashSet();
        var qwenUsed = referenced.Contains(QwenProvider);

        var claude = accounts.For(QuotaFamily.Claude);
        var codex = accounts.For(QuotaFamily.Codex);

        var defs = new Dictionary<string, ResourceDef>(StringComparer.Ordinal);
        void Add(string name, string kind, string scope, string key, int fallback)
        {
            var explicitValue = Int(config, $"{SectionName}:{key}:Capacity");
            var capacity = explicitValue is >= MinCapacity and <= MaxCapacity ? explicitValue.Value : fallback;
            defs[name] = new ResourceDef(name, kind, scope, capacity, [], explicitValue is not null);
        }

        Add(claude, QuotaFamily.Claude, ResourceKeys.ScopeGlobal, "Claude", DefaultClaude);
        Add(codex, QuotaFamily.Codex, ResourceKeys.ScopeGlobal, "Codex", DefaultCodex);
        var declaresLocal = config.GetSection($"{SectionName}:LocalLlm").Exists() || config.GetSection("ResourcePool:Pools:" + LocalLlm).Exists();
        var declaresGpu = config.GetSection($"{SectionName}:Gpu").Exists() || config.GetSection("ResourcePool:Pools:" + Gpu).Exists();
        if (qwenUsed || declaresLocal) Add(LocalLlm, LocalLlm, ResourceKeys.ScopeHost, "LocalLlm", DefaultLocalLlm);
        if (qwenUsed || declaresGpu) Add(Gpu, Gpu, ResourceKeys.ScopeHost, "Gpu", DefaultGpu);

        // The legacy ResourcePool section (deprecated alias, read once): a pool is a resource; a pool of a built-in name is that
        // resource's capacity unless Resources:* sets it (then the validator has already refused the pair).
        foreach (var pool in config.GetSection("ResourcePool:Pools").GetChildren())
        {
            var max = Int(config, $"ResourcePool:Pools:{pool.Key}:MaxConcurrent");
            if (max is null or < MinCapacity) max = MinCapacity;
            max = Math.Min(max.Value, MaxCapacity);
            if (defs.TryGetValue(pool.Key, out var builtIn))
            {
                if (!builtIn.CapacityIsExplicit)
                    defs[pool.Key] = builtIn with { Capacity = max.Value, CapacityIsExplicit = false };
                continue;
            }
            var (kind, scope) = pool.Key switch
            {
                LocalLlm => (LocalLlm, ResourceKeys.ScopeHost),
                Gpu => (Gpu, ResourceKeys.ScopeHost),
                _ => ("custom", ResourceKeys.ScopeGlobal),
            };
            defs[pool.Key] = new ResourceDef(pool.Key, kind, scope, max.Value, [], false); // a legacy value never overwrites an existing row (M4)
        }

        var byProvider = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        void Bind(string provider, string resource)
        {
            if (!defs.ContainsKey(resource)) return;
            if (!byProvider.TryGetValue(provider, out var set)) byProvider[provider] = set = new SortedSet<string>(StringComparer.Ordinal);
            set.Add(resource);
        }

        foreach (var provider in StartupKnownProviders)
        {
            if (QuotaFamily.Of(provider) is { } family) Bind(provider, family == QuotaFamily.Claude ? claude : codex);
            if (provider == QwenProvider) Bind(provider, LocalLlm);
        }
        foreach (var binding in config.GetSection("ResourcePool:ProviderResources").GetChildren())
            foreach (var name in binding.GetChildren().Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v)))
                Bind(binding.Key, name!);

        // Providers listed on each def, for display and the table.
        var withProviders = defs.Values.Select(d => d with
        {
            Providers = byProvider.Where(kv => kv.Value.Contains(d.Name)).Select(kv => kv.Key).OrderBy(p => p, StringComparer.Ordinal).ToList(),
        }).OrderBy(d => d.Name, StringComparer.Ordinal).ToList();

        var wait = Int(config, $"{SectionName}:WaitSeconds") is { } w && w is >= 1 and <= 3600 ? w : DefaultWaitSeconds;
        var busy = Int(config, $"{SectionName}:Gpu:BusyUtilizationPercent") is { } b && b is >= 1 and <= 100 ? b : DefaultBusyUtilizationPercent;
        return new ResourcePlan(
            withProviders,
            byProvider.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value.ToList(), StringComparer.OrdinalIgnoreCase),
            Host(config), TimeSpan.FromSeconds(wait), busy);
    }

    private static readonly string[] StartupKnownProviders = ["stub", "claude-cli", "docker-claude-cli", "docker-codex", "docker-claude-qwen"];
}

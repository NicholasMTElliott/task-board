using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Processing;

namespace TaskBoard.Worker.Configuration;

/// <summary>
/// Pre-flight validation of merged configuration. Flags internally inconsistent
/// setups (e.g. missing DbBoard:Project or an unsupported BoardProvider) that would
/// otherwise fail later with confusing "missing required value" errors.
/// </summary>
public static class StartupConfigValidator
{
    public enum Severity { Warning, Error }

    public readonly record struct Finding(Severity Severity, string Key, string Message);

    private static readonly string[] KnownBoardProviders = { "db" };
    /// <summary>
    /// Recognised provider keys for role providers, candidate overrides, and role
    /// fallbacks. <c>claude-cli</c> stays a valid name: with Docker agents it is the Docker Claude executor.
    /// Internal so other validators (notably <see cref="Models.WorkflowConfigValidator"/>) can
    /// cross-check provider names against the same source of truth.
    /// </summary>
    internal static readonly string[] KnownProviders = { "stub", "claude-cli", "docker-claude-cli", "docker-codex", "docker-claude-qwen" };

    /// <summary>
    /// Accepted values of <c>AgentExecutor</c>. <c>stub</c> runs every provider with the stub agent; the
    /// rest are Docker mode. <c>claude-cli</c> is accepted with a warning (it means <c>docker-claude-cli</c>).
    /// </summary>
    internal static readonly string[] AgentExecutorModes = { "stub", "docker-claude-cli", "docker-codex", "docker-claude-qwen", "claude-cli" };

    /// <summary>A provider name that no longer exists, what replaces it, and the message that says so.</summary>
    internal sealed record RemovedProvider(string Provider, string Replacement, string Message);

    internal static readonly RemovedProvider[] RemovedProviders =
    [
        new("docker-opencode", "docker-claude-qwen",
            "`docker-opencode` was removed (D16). Use `docker-claude-qwen` for local Qwen."),
        new("codex", "docker-codex",
            "The host `codex` executor was removed (P3-1b). Use `docker-codex`."),
    ];

    /// <summary>The removed-provider entry for <paramref name="provider"/>, else null.</summary>
    internal static RemovedProvider? FindRemovedProvider(string? provider) =>
        RemovedProviders.FirstOrDefault(r =>
            string.Equals(r.Provider, provider?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Migration message when <paramref name="provider"/> names a removed executor, else null.
    /// </summary>
    internal static string? RemovedProviderMessage(string? provider) =>
        FindRemovedProvider(provider)?.Message;

    internal const string UnsafeRemovedMessage =
        "`--unsafe` was removed (P3-1b): host agents no longer exist. Agents run only in Docker.";

    /// <summary>Config key shared with the API: <c>subscription</c> (default) or <c>apiKey</c> (P3-2, D19).</summary>
    public const string HarnessAuthKey = "Harness:Auth";

    /// <summary>Providers that sign in without a subscription (local Qwen; the stub needs no sign-in).</summary>
    private static readonly string[] NoSubscriptionProviders = ["docker-claude-qwen", "stub"];

    /// <summary>Null when <c>Harness:Auth</c> is unset or a known value.</summary>
    internal static string? HarnessAuthValueProblem(IConfiguration config)
    {
        var raw = config[HarnessAuthKey];
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() is "subscription" or "apikey"
            ? null
            : $"{HarnessAuthKey}='{raw}' is not recognized. Accepted values: subscription, apiKey.";
    }

    internal static bool IsHarnessApiKey(IConfiguration config) =>
        string.Equals(config[HarnessAuthKey]?.Trim(), "apikey", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <c>Harness:Auth=apiKey</c> in Docker mode is accepted only while every provider the workflow names is local Qwen or the stub:
    /// API-key auth for Claude and Codex isn't built (D19). Null = fine. Stub mode never signs in, so it is always fine.
    /// </summary>
    internal static string? HarnessAuthProblem(IConfiguration config, string normalizedMode, IEnumerable<string> referencedProviders)
    {
        if (!IsHarnessApiKey(config) || normalizedMode == "stub") return null;
        var subscription = referencedProviders
            .Select(p => p.Trim().ToLowerInvariant())
            .Where(p => !NoSubscriptionProviders.Contains(p))
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToList();
        return subscription.Count == 0
            ? null
            : $"Harness:Auth=apiKey, but {string.Join(", ", subscription)} sign in with a subscription; " +
              "API-key auth for Claude and Codex isn't built yet (D19).";
    }

    /// <summary>
    /// Runs all pre-flight checks against the merged configuration and returns
    /// findings. Does not throw — callers decide how to react.
    /// </summary>
    public static IReadOnlyList<Finding> Validate(IConfiguration config)
    {
        var findings = new List<Finding>();

        var rawProvider = config["BoardProvider"];
        var boardProvider = (rawProvider ?? "").Trim().ToLowerInvariant();
        if (boardProvider.Length == 0) boardProvider = "db";

        // ── Error 1: BoardProvider other than db ─────────────────────────────
        if (!KnownBoardProviders.Contains(boardProvider))
        {
            findings.Add(new Finding(Severity.Error, "BoardProvider",
                $"BoardProvider='{rawProvider}' is not supported. " +
                "The only board is the built-in Postgres board: set BoardProvider=db or leave it unset."));
        }

        // ── Error 4: DbBoard / Database incomplete ───────────────────────────
        // Every mode needs the board's project and the database it lives in.
        {
            var missing = new List<string>();
            if (string.IsNullOrWhiteSpace(config["DbBoard:Project"])) missing.Add("DbBoard:Project");
            if (string.IsNullOrWhiteSpace(config["Database:ConnectionString"])) missing.Add("Database:ConnectionString");

            if (missing.Count > 0)
            {
                findings.Add(new Finding(Severity.Error, "DbBoard",
                    $"Required configuration is missing: {string.Join(", ", missing)}. " +
                    "Set them in appsettings.json or as environment variables (use '__' for ':', e.g. DbBoard__Project, Database__ConnectionString); Database:ConnectionString also has --db-connection."));
            }
        }

        // ── Error 8: unknown AgentExecutor value ─────────────────────────────
        // Silently falling back to auto-detect on a typo is the exact misbehavior
        // pattern that hides config bugs.
        var rawExecutor = config["AgentExecutor"];
        if (RemovedProviderMessage(rawExecutor) is { } removedExecutor)
        {
            findings.Add(new Finding(Severity.Error, "AgentExecutor", removedExecutor));
        }
        else if (!string.IsNullOrWhiteSpace(rawExecutor) &&
            !AgentExecutorModes.Contains(rawExecutor.Trim().ToLowerInvariant()))
        {
            findings.Add(new Finding(Severity.Error, "AgentExecutor",
                $"AgentExecutor='{rawExecutor}' is not recognized. " +
                $"Accepted values: {string.Join(", ", AgentExecutorModes)}."));
        }
        else if (string.Equals(rawExecutor?.Trim(), "claude-cli", StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(new Finding(Severity.Warning, "AgentExecutor",
                "AgentExecutor=claude-cli now means docker-claude-cli: the Claude CLI runs only in Docker (P3-1b). " +
                "Change the value to docker-claude-cli."));
        }

        // ── Harness:Auth (P3-2, D19) ─────────────────────────────────────────
        if (HarnessAuthValueProblem(config) is { } harnessAuthValue)
            findings.Add(new Finding(Severity.Error, HarnessAuthKey, harnessAuthValue));

        // ── Unsafe: the host-agent switch is gone ────────────────────────────
        // Config env vars are unprefixed, so an ambient UNSAFE variable also lands here.
        var rawUnsafe = config["Unsafe"]?.Trim();
        if (!string.IsNullOrEmpty(rawUnsafe))
        {
            if (rawUnsafe.ToLowerInvariant() is "true" or "1" or "yes")
            {
                findings.Add(new Finding(Severity.Error, "Unsafe",
                    $"Config key 'Unsafe' is '{rawUnsafe}'. {UnsafeRemovedMessage} Delete the key " +
                    "(an ambient UNSAFE environment variable reaches this check too)."));
            }
            else
            {
                findings.Add(new Finding(Severity.Warning, "Unsafe",
                    "Config key 'Unsafe' does nothing since `--unsafe` was removed (P3-1b). Delete the key."));
            }
        }

        // ── Removed host-CLI sections ────────────────────────────────────────
        // Any key counts, even an empty one.
        foreach (var (section, replacement) in new[]
                 { ("ClaudeCli", DockerClaudeAgentOptions.SectionName), ("CodexCli", DockerCodexAgentOptions.SectionName) })
        {
            var keys = config.GetSection(section).GetChildren().Select(c => c.Key).ToList();
            if (keys.Count == 0) continue;
            findings.Add(new Finding(Severity.Error, section,
                $"Config section '{section}' was removed (P3-1b): host agents no longer exist (keys found: {string.Join(", ", keys)}). " +
                $"Use '{replacement}' instead (budget, timeout and the rest live there). Remove the section."));
        }

        // ── Error 9: legacy `Docker` section is deprecated ───────────────────
        // The legacy `Docker` section only binds to DockerClaudeAgentOptions —
        // it does NOT affect docker-claude-qwen. Operators
        // who set Docker:ImageName expecting it to apply to all Docker executors
        // get a silently-partial result. Force migration so each executor's image
        // is set explicitly in its own section.
        var legacyDockerPresent = SectionHasValues(config.GetSection(DockerClaudeAgentOptions.LegacySectionName));
        if (legacyDockerPresent)
        {
            findings.Add(new Finding(Severity.Error, DockerClaudeAgentOptions.LegacySectionName,
                $"Config section '{DockerClaudeAgentOptions.LegacySectionName}' is populated. " +
                $"This section is deprecated — migrate to '{DockerClaudeAgentOptions.SectionName}'. " +
                "Note: the legacy section ONLY affected docker-claude-cli; if you also use " +
                "docker-claude-qwen, set its image / timeout / etc. " +
                "explicitly under DockerAgents:ClaudeQwen."));
        }

        // ── Error 9b: removed DockerAgents:OpenCode section ──────────────────
        // Presence alone counts, even an empty object.
        if (config.GetSection("DockerAgents").GetChildren().Any(c =>
                string.Equals(c.Key, "OpenCode", StringComparison.OrdinalIgnoreCase)))
        {
            findings.Add(new Finding(Severity.Error, "DockerAgents:OpenCode",
                "Config section 'DockerAgents:OpenCode' is present. " +
                RemovedProviderMessage("docker-opencode") + " Remove the section."));
        }

        // ── Error 9c: ResourcePool binding on a removed provider ─────────────
        foreach (var child in config.GetSection("ResourcePool:ProviderResources").GetChildren())
        {
            if (FindRemovedProvider(child.Key) is not { } removed) continue;
            findings.Add(new Finding(Severity.Error, $"ResourcePool:ProviderResources:{child.Key}",
                removed.Message +
                $" Move the ResourcePool:ProviderResources binding to `{removed.Replacement}`."));
        }

        // ── Resources (P4-4): capacities, wait, host name, the legacy ResourcePool alias ──
        AddResourceFindings(findings, config);

        // ── Error 11: Docker agents must not run as root ────────────────────
        // Claude CLI rejects bypass-permissions mode when run as root/sudo, and
        // root also changes HOME for several CLIs.
        AddRootContainerUserFindings(findings, config, DockerClaudeAgentOptions.SectionName);
        AddRootContainerUserFindings(findings, config, DockerClaudeQwenAgentOptions.SectionName);
        AddRootContainerUserFindings(findings, config, DockerCodexAgentOptions.SectionName);

        // ── Error 12: Docker performance volume paths must be workspace-local ─
        AddPerformanceVolumeFindings(findings, config, DockerClaudeAgentOptions.SectionName);
        AddPerformanceVolumeFindings(findings, config, DockerClaudeQwenAgentOptions.SectionName);
        AddPerformanceVolumeFindings(findings, config, DockerCodexAgentOptions.SectionName);

        // ── Errors 13-15 (P3-1): removed network/socket options, limits, operator mounts ──
        foreach (var section in new[]
                 { DockerClaudeAgentOptions.SectionName, DockerClaudeQwenAgentOptions.SectionName, DockerCodexAgentOptions.SectionName })
        {
            AddRemovedIsolationOptionFindings(findings, config, section);
            AddLimitFindings(findings, config, section);
            AddAdditionalMountFindings(findings, config, section);
        }

        // P3-6: how long a run waits for a free agent slot network.
        var slotWait = config[NetworkSlotOptions.WaitSecondsKey];
        if (slotWait is not null && (!int.TryParse(slotWait, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var waitSeconds) || waitSeconds < 1))
            findings.Add(new Finding(Severity.Error, NetworkSlotOptions.WaitSecondsKey,
                $"{NetworkSlotOptions.WaitSecondsKey} '{slotWait}' must be a whole number of seconds, 1 or more (default 600)."));

        AddModelGatewayFindings(findings, config);

        // P4-2: owner-declared worker tags are flags in the requirement grammar; harnesses are claude, codex or qwen.
        var capabilities = config.GetSection(WorkerCapabilityOptions.SectionName);
        foreach (var tag in capabilities.GetSection(nameof(WorkerCapabilityOptions.Tags)).GetChildren().Select(c => c.Value))
        {
            if (TaskBoard.Board.Capabilities.Requirements.TryParse(tag, out var problem) is not { IsNumber: false } flag)
                findings.Add(new Finding(Severity.Error, $"{WorkerCapabilityOptions.SectionName}:Tags",
                    $"{WorkerCapabilityOptions.SectionName}:Tags entry '{tag}' {problem ?? "is a number requirement; numbers are probed, not declared"}."));
            else if (flag.Name.StartsWith("os:", StringComparison.Ordinal) || flag.Name.StartsWith("harness:", StringComparison.Ordinal))
                findings.Add(new Finding(Severity.Error, $"{WorkerCapabilityOptions.SectionName}:Tags",
                    $"{WorkerCapabilityOptions.SectionName}:Tags entry '{tag}' is probed, not declared (use {WorkerCapabilityOptions.SectionName}:Harnesses for harnesses)."));
        }
        foreach (var h in capabilities.GetSection(nameof(WorkerCapabilityOptions.Harnesses)).GetChildren().Select(c => c.Value?.Trim().ToLowerInvariant()))
        {
            if (h is not ("claude" or "codex" or "qwen"))
                findings.Add(new Finding(Severity.Error, $"{WorkerCapabilityOptions.SectionName}:Harnesses",
                    $"{WorkerCapabilityOptions.SectionName}:Harnesses entry '{h}' must be claude, codex or qwen."));
        }

        return findings;
    }

    /// <summary>Claude options removed in P3-b (D24): the container holds no Claude login and never the real token.</summary>
    internal static readonly string[] RemovedClaudeCredentialOptions = { "TokenFile", "CredentialPath", "CredentialMountPoint" };

    private static void AddModelGatewayFindings(List<Finding> findings, IConfiguration config)
    {
        var claude = config.GetSection(DockerClaudeAgentOptions.SectionName);
        foreach (var name in RemovedClaudeCredentialOptions)
        {
            if (!claude.GetChildren().Any(c => string.Equals(c.Key, name, StringComparison.OrdinalIgnoreCase))) continue;
            findings.Add(new Finding(Severity.Error, $"{DockerClaudeAgentOptions.SectionName}:{name}",
                $"{DockerClaudeAgentOptions.SectionName}:{name} was removed in P3-b (D24): Claude agents get a signed run token for the model gateway and never a login or the real token. " +
                $"The gateway reads the setup token from ~/.aiboard/claude.env; move that file with the {ClaudeTokenFile.PathVariable} environment variable. Remove the setting."));
        }

        var gateway = config.GetSection(ModelGatewayOptions.SectionName);
        var url = gateway["Url"];
        if (!string.IsNullOrWhiteSpace(url) && !string.Equals(url.Trim(), ModelGatewayOptions.DefaultUrl, StringComparison.Ordinal))
            findings.Add(new Finding(Severity.Error, $"{ModelGatewayOptions.SectionName}:Url",
                $"{ModelGatewayOptions.SectionName}:Url must be {ModelGatewayOptions.DefaultUrl} (the compose service on the agents network); got '{url}'."));
        if (gateway.GetChildren().Any(c => string.Equals(c.Key, nameof(ModelGatewayOptions.KeyFile), StringComparison.OrdinalIgnoreCase)))
            findings.Add(new Finding(Severity.Error, $"{ModelGatewayOptions.SectionName}:KeyFile",
                $"{ModelGatewayOptions.SectionName}:KeyFile is not a setting: the run-token key path comes only from the {ModelGatewayKey.PathVariable} environment variable or ~/.aiboard/model-gw.key."));

        // The tool gateway (P3-3) the same way: the address and the container are fixed, the key path comes from the owner file.
        var tools = config.GetSection(ToolGatewayOptions.SectionName);
        var toolUrl = tools["Url"];
        if (!string.IsNullOrWhiteSpace(toolUrl) && !string.Equals(toolUrl.Trim(), ToolGatewayOptions.DefaultUrl, StringComparison.Ordinal))
            findings.Add(new Finding(Severity.Error, $"{ToolGatewayOptions.SectionName}:Url",
                $"{ToolGatewayOptions.SectionName}:Url must be {ToolGatewayOptions.DefaultUrl} (the compose service on the agents network); got '{toolUrl}'."));
        var toolContainer = tools["Container"];
        if (!string.IsNullOrWhiteSpace(toolContainer) && !string.Equals(toolContainer.Trim(), ToolGatewayOptions.DefaultContainer, StringComparison.Ordinal))
            findings.Add(new Finding(Severity.Error, $"{ToolGatewayOptions.SectionName}:Container",
                $"{ToolGatewayOptions.SectionName}:Container must be {ToolGatewayOptions.DefaultContainer}; got '{toolContainer}'."));
        if (tools.GetChildren().Any(c => string.Equals(c.Key, nameof(ToolGatewayOptions.KeyFile), StringComparison.OrdinalIgnoreCase)))
            findings.Add(new Finding(Severity.Error, $"{ToolGatewayOptions.SectionName}:KeyFile",
                $"{ToolGatewayOptions.SectionName}:KeyFile is not a setting: the tool-token key path comes only from the {ToolsKey.PathVariable} environment variable or ~/.aiboard/tools.key."));
    }

    /// <summary>Option names removed in P3-1 (agents always run on the internal network behind the egress proxy).</summary>
    internal static readonly string[] RemovedIsolationOptions =
        { "NetworkMode", "MountHostDockerSocket", "HostDockerSocketPath", "ContainerDockerSocketPath", "GroupAdd" };

    private static void AddRemovedIsolationOptionFindings(List<Finding> findings, IConfiguration config, string sectionName)
    {
        var section = config.GetSection(sectionName);
        foreach (var name in RemovedIsolationOptions)
        {
            // Presence alone counts, even an empty value or an empty list.
            if (!section.GetChildren().Any(c => string.Equals(c.Key, name, StringComparison.OrdinalIgnoreCase)))
                continue;
            findings.Add(new Finding(Severity.Error, $"{sectionName}:{name}",
                $"{sectionName}:{name} was removed in P3-1: agents always run alone on an internal slot network (aiboard-slot-NN) " +
                "behind the egress proxy, with no host network and no Docker socket (docs/DockerSandbox.md → Network and limits). " +
                "Remove the setting."));
        }
    }

    private static void AddLimitFindings(List<Finding> findings, IConfiguration config, string sectionName)
    {
        var probe = new ProbeOptions();
        var section = config.GetSection(sectionName);
        void Take(string name, Action<string> set)
        {
            var child = section.GetChildren().FirstOrDefault(c => string.Equals(c.Key, name, StringComparison.OrdinalIgnoreCase));
            if (child is not null) set(child.Value ?? "");
        }
        Take(nameof(DockerAgentOptionsBase.MemoryLimit), v => probe.MemoryLimit = v);
        Take(nameof(DockerAgentOptionsBase.CpuLimit), v => probe.CpuLimit = v);
        Take(nameof(DockerAgentOptionsBase.TmpSize), v => probe.TmpSize = v);
        Take(nameof(DockerAgentOptionsBase.HomeSize), v => probe.HomeSize = v);
        Take(nameof(DockerAgentOptionsBase.PidsLimit), v => probe.PidsLimit = int.TryParse(v, out var n) ? n : 0);
        Take(nameof(DockerAgentOptionsBase.AgentUid), v => probe.AgentUid = int.TryParse(v, out var n) ? n : -1);
        Take(nameof(DockerAgentOptionsBase.AgentGid), v => probe.AgentGid = int.TryParse(v, out var n) ? n : -1);
        foreach (var problem in AgentRunProfile.LimitProblems(probe))
            findings.Add(new Finding(Severity.Error, sectionName, $"{sectionName}: {problem}"));
    }

    private static void AddAdditionalMountFindings(List<Finding> findings, IConfiguration config, string sectionName)
    {
        foreach (var mount in config.GetSection($"{sectionName}:AdditionalMounts").GetChildren())
        {
            var host = mount["HostPath"] ?? "";
            var container = mount["ContainerPath"] ?? "";
            var readOnly = bool.TryParse(mount["ReadOnly"], out var ro) && ro;
            if (AgentRunProfile.MountProblem(host, container, readOnly, protectedFile: config["Database:PasswordFile"]) is { } problem)
                findings.Add(new Finding(Severity.Error, mount.Path, $"{mount.Path}: {problem}"));
        }
    }

    private sealed class ProbeOptions : DockerAgentOptionsBase;

    /// <summary>
    /// Emits warnings (if any) and errors (if any). Returns <c>false</c> when
    /// any <see cref="Severity.Error"/> finding is present, so the caller can
    /// abort startup.
    /// </summary>
    public static bool LogAndMaybeExit(IReadOnlyList<Finding> findings, ILogger logger)
    {
        foreach (var f in findings.Where(x => x.Severity == Severity.Warning))
            logger.LogWarning("Config warning [{Key}]: {Message}", f.Key, f.Message);

        var errors = findings.Where(x => x.Severity == Severity.Error).ToList();
        foreach (var f in errors)
            logger.LogError("Config error [{Key}]: {Message}", f.Key, f.Message);

        return errors.Count == 0;
    }

    private static bool SectionHasValues(IConfigurationSection section)
    {
        // "Populated" = at least one child with a non-whitespace value.
        foreach (var child in section.GetChildren())
        {
            if (!string.IsNullOrWhiteSpace(child.Value)) return true;
            // Nested section with content also counts.
            if (SectionHasValues(child)) return true;
        }
        return false;
    }

    /// <summary>The <c>Resources</c> section (P4-4): each capacity 1 to 64 (whole numbers), the wait and the busy threshold in range,
    /// a usable <c>Worker:Host</c>, and the deprecated <c>ResourcePool</c> alias (a warning; an error where it fights <c>Resources</c>).</summary>
    private static void AddResourceFindings(List<Finding> findings, IConfiguration config)
    {
        foreach (var key in new[] { "Claude", "Codex", "LocalLlm", "Gpu" })
        {
            var full = $"{ResourceConfig.SectionName}:{key}:Capacity";
            var raw = config[full];
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (!int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n)
                || n < ResourceConfig.MinCapacity || n > ResourceConfig.MaxCapacity)
                findings.Add(new Finding(Severity.Error, full,
                    $"{full} is '{raw}'. A capacity is a whole number from {ResourceConfig.MinCapacity} to {ResourceConfig.MaxCapacity}."));
        }

        void Range(string key, int min, int max)
        {
            var raw = config[key];
            if (string.IsNullOrWhiteSpace(raw)) return;
            if (!int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) || n < min || n > max)
                findings.Add(new Finding(Severity.Error, key, $"{key} is '{raw}'. It must be a whole number from {min} to {max}."));
        }
        Range($"{ResourceConfig.SectionName}:WaitSeconds", 1, 3600);
        Range($"{ResourceConfig.SectionName}:Gpu:BusyUtilizationPercent", 1, 100);

        if (config["Worker:Host"] is { } host && (string.IsNullOrWhiteSpace(host) || host.Length > 80 || host.Any(char.IsControl)))
            findings.Add(new Finding(Severity.Error, "Worker:Host",
                "Worker:Host names this machine in resource lease keys. Use 1 to 80 printable characters, or leave it unset (the machine name)."));

        // A quota account label is the resource name of the Claude / Codex cap: it must not be one of the fixed names.
        foreach (var key in new[] { "Quota:ClaudeAccount", "Quota:CodexAccount" })
            if (config[key]?.Trim() is { } label
                && (label == ResourceConfig.Gpu || label == ResourceConfig.LocalLlm))
                findings.Add(new Finding(Severity.Error, key,
                    $"{key} '{label}' is a fixed resource name (the label is also the name of the login's concurrency cap). Choose another label."));

        // The deprecated alias: pools and provider bindings become resources. One warning per key; an error where it contradicts
        // an explicit Resources capacity for the same resource.
        var claude = config["Quota:ClaudeAccount"]?.Trim() is { Length: > 0 } c ? c : TaskBoard.Board.Quota.QuotaFamily.DefaultAccount(TaskBoard.Board.Quota.QuotaFamily.Claude);
        var codex = config["Quota:CodexAccount"]?.Trim() is { Length: > 0 } x ? x : TaskBoard.Board.Quota.QuotaFamily.DefaultAccount(TaskBoard.Board.Quota.QuotaFamily.Codex);
        foreach (var pool in config.GetSection("ResourcePool:Pools").GetChildren())
        {
            var key = $"ResourcePool:Pools:{pool.Key}";
            var replacement = pool.Key == ResourceConfig.LocalLlm ? "Resources:LocalLlm:Capacity"
                : pool.Key == ResourceConfig.Gpu ? "Resources:Gpu:Capacity"
                : pool.Key == claude ? "Resources:Claude:Capacity"
                : pool.Key == codex ? "Resources:Codex:Capacity"
                : null;
            if (replacement is not null && !string.IsNullOrWhiteSpace(config[replacement]))
            {
                findings.Add(new Finding(Severity.Error, key,
                    $"{key} and {replacement} both set the capacity of '{pool.Key}'. Remove the deprecated ResourcePool entry."));
                continue;
            }
            var max = pool["MaxConcurrent"];
            if (!string.IsNullOrWhiteSpace(max)
                && (!int.TryParse(max, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) || n < 1))
                findings.Add(new Finding(Severity.Error, $"{key}:MaxConcurrent", $"{key}:MaxConcurrent is '{max}'. A capacity is a whole number from 1 to {ResourceConfig.MaxCapacity}."));
            else if (int.TryParse(max, out var big) && big > ResourceConfig.MaxCapacity)
                findings.Add(new Finding(Severity.Warning, $"{key}:MaxConcurrent", $"{key}:MaxConcurrent is {big}; a capacity is at most {ResourceConfig.MaxCapacity} and is clamped."));
            findings.Add(new Finding(Severity.Warning, key,
                $"ResourcePool is deprecated (P4-4): '{pool.Key}' now works as a database-backed resource of that name" +
                (replacement is null ? "." : $", the same as {replacement}. Move the value there.")));
        }
        foreach (var binding in config.GetSection("ResourcePool:ProviderResources").GetChildren())
        {
            if (FindRemovedProvider(binding.Key) is not null) continue; // reported as an error above
            findings.Add(new Finding(Severity.Warning, $"ResourcePool:ProviderResources:{binding.Key}",
                $"ResourcePool:ProviderResources:{binding.Key} is deprecated (P4-4) and still works as a binding of that provider to the named resource(s)."));
        }
    }

    private static void AddRootContainerUserFindings(
        List<Finding> findings, IConfiguration config, string sectionName)
    {
        var key = $"{sectionName}:ContainerUser";
        var value = config[key]?.Trim();
        if (string.IsNullOrWhiteSpace(value)) return;

        if (!IsRootUser(value)) return;

        findings.Add(new Finding(Severity.Error, key,
            $"{key} is set to '{value}', which runs the agent CLI as root. " +
            "Claude CLI rejects bypass-permissions mode under root/sudo, and other CLIs may drift to /root for credentials. " +
            "Leave ContainerUser unset (the image's non-root agent user), or set a non-zero uid[:gid]."));
    }

    private static bool IsRootUser(string value)
    {
        // Both parts count: root as a name or as any spelling of zero ("0", "00", "+0"), user or group.
        return value.Split(':').Any(part =>
        {
            var p = part.Trim();
            return string.Equals(p, "root", StringComparison.OrdinalIgnoreCase)
                   || System.Text.RegularExpressions.Regex.IsMatch(p, @"^\+?0+$");
        });
    }

    private static void AddPerformanceVolumeFindings(
        List<Finding> findings, IConfiguration config, string sectionName)
    {
        var section = config.GetSection($"{sectionName}:PerformanceVolumes");
        foreach (var child in section.GetChildren())
        {
            if (string.IsNullOrWhiteSpace(child.Value))
                continue;

            try
            {
                DockerMountBuilderBase.NormalizePerformanceVolumePath(child.Value);
            }
            catch (ArgumentException ex)
            {
                findings.Add(new Finding(Severity.Error, child.Path,
                    $"Invalid Docker performance volume path '{child.Value}'. {ex.Message}"));
            }
        }
    }
}

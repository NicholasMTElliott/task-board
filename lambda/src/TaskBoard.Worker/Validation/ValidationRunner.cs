using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;

namespace TaskBoard.Worker.Validation;

/// <summary>
/// Read-only validation pass: loads workflow config, runs static checks,
/// filesystem (prompt file) checks, and Docker image presence.
/// Exits with code 1 if any Error finding is produced, else 0.
/// </summary>
public sealed class ValidationRunner(
    WorkflowConfig config,
    IDockerImageProbe dockerImageProbe,
    ILogger<ValidationRunner> logger,
    IEgressCheck? egressCheck = null,
    string? agentExecutor = null,
    Processing.ICapabilityProbe? capabilityProbe = null,
    TaskBoard.Board.Claims.PgWorkers? workers = null,
    string? project = null)
{
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var findings = new List<ValidationFinding>();

        // Pass 1: static config checks (reuse existing validator)
        foreach (var msg in WorkflowConfigValidator.Validate(config, validatePolling: true))
            findings.Add(new ValidationFinding(ValidationSeverity.Error, "static", "", msg));

        // Pass 2: prompt files on disk
        findings.AddRange(CheckPromptFiles(config));

        // In Docker mode (any docker-* AgentExecutor) the `claude-cli` provider is an alias of the Docker Claude executor.
        // Roles that name no provider default to claude-cli (workflow.classic.json). In stub mode it needs no image.
        var dockerMode = !string.IsNullOrWhiteSpace(agentExecutor)
                         && !string.Equals(agentExecutor.Trim(), "stub", StringComparison.OrdinalIgnoreCase);

        // Pass 3: docker images for every docker-* provider referenced by the
        // workflow (roles AND candidate overrides), plus claude-cli in Docker mode.
        // Catches the "workflow loads fine but runtime fails on missing image" case.
        try
        {
            var providers = config.GetAllReferencedProviders()
                .Where(p => dockerMode || !string.Equals(p, "claude-cli", StringComparison.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var checks = await dockerImageProbe.CheckAsync(providers, ct);
            foreach (var c in checks)
            {
                if (c.ExistsLocally) continue;
                var hint = c.ProviderKey switch
                {
                    "claude-cli" or "docker-claude-cli" => "build via scripts/build-sandbox.ps1",
                    "docker-claude-qwen" => "build via scripts/build-sandbox.ps1 (reuses the Claude image)",
                    "docker-codex" => "build via scripts/build-codex-sandbox.ps1",
                    _ => null,
                };
                findings.Add(new ValidationFinding(
                    ValidationSeverity.Warning, "docker-image",
                    c.ProviderKey,
                    $"Docker image '{c.ImageName}' not found locally for provider '{c.ProviderKey}'. " +
                    (string.IsNullOrEmpty(c.ProbeError) ? "" : $"docker stderr: {c.ProbeError}"),
                    hint));
            }
        }
        catch (Exception ex)
        {
            findings.Add(new ValidationFinding(
                ValidationSeverity.Info, "docker-image", "",
                $"Docker image probe failed (Docker may be unavailable): {ex.Message}. Skipped."));
        }

        // Pass 4: agent isolation (internal network + egress proxy) for workflows that use Docker providers.
        if (egressCheck is not null)
        {
            var referenced = config.GetAllReferencedProviders();
            var dockerProviders = referenced
                .Where(p => p.StartsWith("docker-", StringComparison.OrdinalIgnoreCase)).ToList();
            var claudeAlias = dockerMode
                              && referenced.Contains("claude-cli", StringComparer.OrdinalIgnoreCase);
            if (dockerProviders.Count > 0 || claudeAlias)
            {
                try
                {
                    await egressCheck.EnsureAsync(
                        needsLlmNet: dockerProviders.Contains("docker-claude-qwen", StringComparer.OrdinalIgnoreCase), ct);
                    // Claude goes through the model gateway (P3-b).
                    if (claudeAlias || referenced.Contains("docker-claude-cli", StringComparer.OrdinalIgnoreCase))
                        await egressCheck.EnsureModelGatewayAsync(ct);
                }
                catch (EgressUnavailableException ex)
                {
                    findings.Add(new ValidationFinding(
                        ValidationSeverity.Warning, "egress", "", ex.Message,
                        "pwsh scripts/egress-proxy.ps1 up"));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    findings.Add(new ValidationFinding(
                        ValidationSeverity.Info, "egress", "",
                        $"Egress check failed (Docker may be unavailable): {ex.Message}. Skipped."));
                }
            }
        }

        // Pass 5 (P4-2): a requirement no running worker offers, and this worker lacks, would park its cards.
        if (capabilityProbe is not null)
            await CheckRequirementsAsync(findings, ct);

        return Report(findings);
    }

    private async Task CheckRequirementsAsync(List<ValidationFinding> findings, CancellationToken ct)
    {
        try
        {
            var own = await capabilityProbe!.ProbeAsync(ct);
            var live = workers is not null && project is not null
                ? await workers.LiveCapabilitiesAsync(project, 45, ct)
                : [];
            var known = live.Where(w => !w.IsUnknown).Append(own).ToList();
            foreach (var (key, state) in config.States)
            {
                foreach (var req in Processing.CapabilitySpecs.For(config, state))
                {
                    if (known.Any(w => TaskBoard.Board.Capabilities.CapabilityMatch.Meets(req, w))) continue;
                    findings.Add(new ValidationFinding(
                        ValidationSeverity.Warning, "capability", key,
                        $"State '{state.Name}' needs `{req}`, and no running worker advertises it (this one does not either). " +
                        "Its cards will wait until one does.",
                        "Declare it under Worker:Capabilities:Tags on the right worker, or fix the name in `requires`."));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            findings.Add(new ValidationFinding(ValidationSeverity.Info, "capability", "",
                $"Capability check failed: {ex.Message}. Skipped."));
        }
    }

    private int Report(IReadOnlyList<ValidationFinding> findings)
    {
        var errors = findings.Where(f => f.Severity == ValidationSeverity.Error).ToList();
        var warnings = findings.Where(f => f.Severity == ValidationSeverity.Warning).ToList();
        var infos = findings.Where(f => f.Severity == ValidationSeverity.Info).ToList();

        foreach (var f in errors) Emit(f);
        foreach (var f in warnings) Emit(f);
        foreach (var f in infos) Emit(f);

        logger.LogInformation(
            "Validation complete: {Errors} error(s), {Warnings} warning(s), {Infos} info.",
            errors.Count, warnings.Count, infos.Count);

        return errors.Count == 0 ? 0 : 1;
    }

    private void Emit(ValidationFinding f)
    {
        var path = string.IsNullOrEmpty(f.Path) ? "" : $" [{f.Path}]";
        var hint = string.IsNullOrEmpty(f.Hint) ? "" : $" (hint: {f.Hint})";
        var line = $"[{f.Category}]{path} {f.Message}{hint}";

        switch (f.Severity)
        {
            case ValidationSeverity.Error: logger.LogError("{Line}", line); break;
            case ValidationSeverity.Warning: logger.LogWarning("{Line}", line); break;
            default: logger.LogInformation("{Line}", line); break;
        }
    }

    private static List<ValidationFinding> CheckPromptFiles(WorkflowConfig config)
    {
        var findings = new List<ValidationFinding>();
        var baseDir = config.ConfigDirectory ?? Directory.GetCurrentDirectory();
        var checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referencedRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (stateId, state) in config.States)
        {
            if (state.Steps is { Count: > 0 })
            {
                foreach (var step in state.Steps)
                {
                    Check(step.TaskPromptFile, $"states[{stateId}].steps[{step.Name}].taskPromptFile");
                    if (!string.IsNullOrWhiteSpace(step.Role)) referencedRoles.Add(step.Role);
                }
            }

            if (state.GateCheck is { } gc)
            {
                Check(gc.TaskPromptFile, $"states[{stateId}].gateCheck.taskPromptFile");
                if (!string.IsNullOrWhiteSpace(gc.Role)) referencedRoles.Add(gc.Role);
            }

            if (state.OptionalSteps is { Count: > 0 })
            {
                foreach (var opt in state.OptionalSteps)
                {
                    Check(opt.TaskPromptFile, $"states[{stateId}].optionalSteps[{opt.Name}].taskPromptFile");
                    if (!string.IsNullOrWhiteSpace(opt.Role)) referencedRoles.Add(opt.Role);
                }
            }
        }

        if (config.MergeResolution is { Role: { Length: > 0 } mrRole })
            referencedRoles.Add(mrRole);

        foreach (var roleName in referencedRoles)
        {
            if (config.Roles.TryGetValue(roleName, out var role))
                Check(role.SystemPromptFile, $"roles[{roleName}].systemPromptFile");
        }

        return findings;

        void Check(string? rel, string path)
        {
            if (string.IsNullOrWhiteSpace(rel)) return;
            var resolved = Path.GetFullPath(Path.IsPathRooted(rel) ? rel : Path.Combine(baseDir, rel));
            if (!checkedPaths.Add(resolved)) return;
            if (!File.Exists(resolved))
                findings.Add(new ValidationFinding(
                    ValidationSeverity.Error, "prompt", path,
                    $"File not found: '{rel}' (resolved to '{resolved}')."));
        }
    }
}

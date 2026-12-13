using System.Globalization;
using System.Runtime.InteropServices;
using TaskBoard.Board.Capabilities;
using TaskBoard.Worker.Clients;

namespace TaskBoard.Worker.Processing;

/// <summary>Config section <c>Worker:Capabilities</c> (P4-2).</summary>
public sealed class WorkerCapabilityOptions
{
    public const string SectionName = "Worker:Capabilities";

    /// <summary>Owner-declared flags this worker has (<c>godot</c>, <c>broker</c>). Trusted, never probed. Grammar: see <c>Requirements</c>.</summary>
    public List<string> Tags { get; set; } = [];

    /// <summary>
    /// Harnesses this worker offers (<c>claude</c>, <c>codex</c>, <c>qwen</c>). Null = derived: every Docker executor the
    /// workflow references whose sandbox image is present (H1).
    /// </summary>
    public List<string>? Harnesses { get; set; }
}

/// <summary>Reads what this worker can run. A seam: unit tests give canned results; no probe runs in them.</summary>
public interface ICapabilityProbe
{
    Task<WorkerCapabilities> ProbeAsync(CancellationToken ct);
}

/// <summary>The GPU of THIS host, read by the worker itself (no Docker call, no request to any model server).</summary>
public interface IGpuReader
{
    Task<GpuInfo?> ReadAsync(CancellationToken ct);
}

/// <summary>
/// One read-only <c>nvidia-smi</c> query. A missing binary or a non-zero exit means no GPU, never an error. With several GPUs
/// the one with the most VRAM counts.
/// </summary>
public sealed class NvidiaSmiGpuReader(ProcessRunnerDelegate? run = null) : IGpuReader
{
    private readonly ProcessRunnerDelegate _run = run ?? ProcessRunner.RunProcessAsync;

    public async Task<GpuInfo?> ReadAsync(CancellationToken ct)
    {
        try
        {
            var (exit, stdout, _) = await _run("nvidia-smi",
                ["--query-gpu=name,memory.total", "--format=csv,noheader,nounits"], Directory.GetCurrentDirectory(), 5, ct,
                agentName: "GPU probe");
            return exit == 0 ? Parse(stdout) : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    /// <summary>CSV lines <c>name, MiB</c>; MiB rounds to whole GB. Null when no line parses.</summary>
    public static GpuInfo? Parse(string csv)
    {
        GpuInfo? best = null;
        foreach (var raw in csv.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var comma = raw.LastIndexOf(',');
            if (comma <= 0) continue;
            if (!double.TryParse(raw[(comma + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mib) || mib <= 0) continue;
            var gpu = new GpuInfo(raw[..comma].Trim(), (int)Math.Round(mib / 1024.0, MidpointRounding.AwayFromZero));
            if (best is null || gpu.VramGb > best.VramGb) best = gpu;
        }
        return best;
    }
}

/// <summary>The sandbox image per harness (the Qwen harness runs the Claude image).</summary>
public sealed record HarnessImages(string Claude, string Codex, string Qwen);

/// <summary>
/// Probes facts at startup and every five minutes (A5), cheap and without side effects: <c>docker info</c>, one
/// <c>docker image inspect</c> per referenced harness, the OS and memory the runtime reports, and one <c>nvidia-smi</c> query.
/// For Qwen the only extra condition is the egress check's own fact: our proxy container is attached to the local-model network.
/// No credential file is read or stat'd, and no model server is contacted. A stub worker advertises every harness and
/// Docker (A2), so it still runs every card.
/// </summary>
public sealed class CapabilityProbe(
    bool dockerMode,
    IReadOnlySet<string> referencedProviders,
    HarnessImages images,
    WorkerCapabilityOptions options,
    IGpuReader gpu,
    ILogger<CapabilityProbe> logger,
    ProcessRunnerDelegate? run = null) : ICapabilityProbe
{
    private readonly ProcessRunnerDelegate _run = run ?? ProcessRunner.RunProcessAsync;

    public async Task<WorkerCapabilities> ProbeAsync(CancellationToken ct)
    {
        if (!dockerMode)
        {
            // A2: the stub runs every card, so it offers what the IMPLICIT requirements ask for and nothing else. Its machine facts,
            // a GPU on the host and any declared tag are not advertised: the stub must never satisfy something asked for explicitly
            // (`gpu`, `os:linux`, `ram>=16`, `godot`), or it would "complete" a card that needs the real thing. The OS is the word
            // "stub", so it is a known worker (it is not the unknown of an older build) that meets no explicit requirement.
            if (options.Tags.Count > 0)
                logger.LogWarning("Worker:Capabilities:Tags is ignored under the stub executor: it satisfies no explicit requirement");
            return new WorkerCapabilities(
                Os: "stub", RamGb: 0, Cpu: 0, Gpu: null,
                Flags: ["docker", "executor:stub", "harness:claude", "harness:codex", "harness:qwen"],
                ProbedAt: DateTimeOffset.UtcNow);
        }

        var flags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tag in options.Tags)
        {
            if (Requirements.TryParse(tag, out var problem) is { IsNumber: false } flag) flags.Add(flag.Name);
            else logger.LogWarning("Ignoring Worker:Capabilities:Tags entry '{Tag}': {Problem}", tag, problem ?? "numbers are probed, not declared");
        }

        // A real Docker worker takes resource leases (P4-4), so a full slot can hold a card from it. The stub above does not advertise this:
        // it takes no leases, and a card it can run is never held by a full cap.
        flags.Add(TaskBoard.Board.Resources.ResourceMapping.LeasesFlag);

        if (await DockerUpAsync(ct))
        {
            flags.Add("docker");
            foreach (var harness in await HarnessesAsync(ct)) flags.Add($"harness:{harness}");
        }
        else
        {
            logger.LogWarning("Docker did not answer: this worker advertises no docker and no harness until it does");
        }

        GpuInfo? card = null;
        try { card = await gpu.ReadAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogDebug(ex, "GPU probe failed"); }
        if (card is not null) flags.Add("gpu");

        return new WorkerCapabilities(
            Os: OsName(),
            RamGb: (int)Math.Round(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024.0 * 1024 * 1024), MidpointRounding.AwayFromZero),
            Cpu: Environment.ProcessorCount,
            Gpu: card,
            Flags: flags.Order(StringComparer.Ordinal).ToList(),
            ProbedAt: DateTimeOffset.UtcNow);
    }

    internal static string OsName() =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows"
        : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "macos" : "linux";

    private async Task<bool> DockerUpAsync(CancellationToken ct) => (await Docker(["info"], 3, ct)).Exit == 0;

    private async Task<IReadOnlyList<string>> HarnessesAsync(CancellationToken ct)
    {
        // Declared in config: trusted, and not tied to the workflow or the images. Qwen still needs the one network fact (M4).
        if (options.Harnesses is { } declared)
        {
            var list = declared.Select(h => h.Trim().ToLowerInvariant()).Where(h => h is "claude" or "codex" or "qwen").Distinct().ToList();
            if (list.Contains("qwen") && !await ProxyOnLocalModelNetworkAsync(ct))
            {
                logger.LogInformation("The egress proxy is not on {Network}: this worker does not offer harness:qwen", AgentRunProfile.LlmNetwork);
                list.Remove("qwen");
            }
            return list;
        }

        // Derived (H1): every Docker executor the workflow references, whatever docker-* mode this worker runs in.
        var providers = referencedProviders.Select(p => p.Trim().ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        var wanted = new List<(string Harness, string Image)>();
        if (providers.Any(p => p is "claude-cli" or "docker-claude-cli")) wanted.Add(("claude", images.Claude));
        if (providers.Contains("docker-codex")) wanted.Add(("codex", images.Codex));
        if (providers.Contains("docker-claude-qwen")) wanted.Add(("qwen", images.Qwen));

        var present = new List<string>();
        foreach (var (harness, image) in wanted)
        {
            if ((await Docker(["image", "inspect", image], 5, ct)).Exit != 0)
            {
                logger.LogInformation("Sandbox image {Image} is missing: this worker does not offer harness:{Harness}", image, harness);
                continue;
            }
            if (harness == "qwen" && !await ProxyOnLocalModelNetworkAsync(ct))
            {
                logger.LogInformation("The egress proxy is not on {Network}: this worker does not offer harness:qwen", AgentRunProfile.LlmNetwork);
                continue;
            }
            present.Add(harness);
        }
        return present;
    }

    /// <summary>The egress check's own fact: our proxy container is attached to the local-model network. Nothing else is asked.</summary>
    private async Task<bool> ProxyOnLocalModelNetworkAsync(CancellationToken ct)
    {
        var (exit, stdout) = await Docker(["inspect", AgentRunProfile.ProxyContainer, "--format", "{{json .NetworkSettings.Networks}}"], 5, ct);
        if (exit != 0) return false;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(stdout.Trim());
            return doc.RootElement.EnumerateObject().Any(p => p.Name == AgentRunProfile.LlmNetwork);
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    private async Task<(int Exit, string Stdout)> Docker(string[] args, int seconds, CancellationToken ct)
    {
        try
        {
            var (exit, stdout, _) = await _run("docker", args, Directory.GetCurrentDirectory(), seconds, ct, agentName: "Capability probe");
            return (exit, stdout);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return (-1, ""); }
    }
}

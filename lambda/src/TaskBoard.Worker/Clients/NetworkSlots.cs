using System.Globalization;
using System.Text.RegularExpressions;

namespace TaskBoard.Worker.Clients;

/// <summary>Settings of the agent slot networks (P3-6). <c>DockerAgents:SlotWaitSeconds</c> binds <see cref="WaitSeconds"/>.</summary>
public sealed class NetworkSlotOptions
{
    public const string WaitSecondsKey = "DockerAgents:SlotWaitSeconds";

    /// <summary>How long a run waits for a free slot before it gives up (the card then stays in its column and runs again later).</summary>
    public int WaitSeconds { get; set; } = 600;

    /// <summary>Pause between two sweeps over the slots while all are busy. A test seam; production keeps 5 s.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Slot network names. Null = <see cref="NetworkSlots.DefaultSlotNames"/>. A test seam: tests use their own, never the owner's.</summary>
    public IReadOnlyList<string>? SlotNames { get; set; }

    /// <summary>Folder of the slot lock files. Null = <c>%LOCALAPPDATA%/aiboard/net-slots</c>. A test seam.</summary>
    public string? LockDirectory { get; set; }

    /// <summary>Containers that belong on every slot besides the agent (the services). Null = the three compose services.</summary>
    public IReadOnlyList<string>? ServiceContainers { get; set; }
}

/// <summary>One leased slot network. Disposing releases the lock; do it only after the container is gone.</summary>
public interface INetworkSlotLease : IAsyncDisposable
{
    /// <summary>The slot network the agent container must run on (<c>--network</c>).</summary>
    string Network { get; }
}

/// <summary>Hands out one slot network per agent container, so two agents never share a network (P3-6).</summary>
public interface INetworkSlots
{
    /// <summary>
    /// Waits for a free slot and returns its lease. Throws <see cref="EgressUnavailableException"/> when no slot frees up in time
    /// or a slot network is missing or wrongly configured; the caller's own cancellation propagates.
    /// </summary>
    Task<INetworkSlotLease> LeaseAsync(CancellationToken cancellationToken);
}

/// <summary>DI registration of the slot source (Docker mode). The Docker executors take <see cref="INetworkSlots"/> from the container.</summary>
public static class NetworkSlotsRegistration
{
    public static Microsoft.Extensions.DependencyInjection.IServiceCollection AddNetworkSlots(
        this Microsoft.Extensions.DependencyInjection.IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        var wait = configuration.GetValue<int?>(NetworkSlotOptions.WaitSecondsKey) ?? new NetworkSlotOptions().WaitSeconds;
        services.AddSingleton(new NetworkSlotOptions { WaitSeconds = wait });
        services.AddSingleton<INetworkSlots>(sp => new NetworkSlots(
            sp.GetRequiredService<ProjectKey>(),
            [
                sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DockerClaudeAgentOptions>>().Value.ContainerNamePrefix,
                sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DockerCodexAgentOptions>>().Value.ContainerNamePrefix,
                sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DockerClaudeQwenAgentOptions>>().Value.ContainerNamePrefix,
            ],
            sp.GetRequiredService<NetworkSlotOptions>(),
            logger: sp.GetRequiredService<ILogger<NetworkSlots>>()));
        return services;
    }
}

/// <summary>What the three Docker executors do before a run: lease a slot, or refuse to run (P3-6, fail closed).</summary>
public static class NetworkSlotLeasing
{
    /// <summary>
    /// Returns the lease. With no <see cref="INetworkSlots"/> the run is refused, unless the executor was built for a unit test
    /// (<paramref name="allowUnleased"/> true, or null with <see cref="AgentRunProfile.AllowUnleasedForTests"/> set); then it returns
    /// null and the caller uses <see cref="AgentRunProfile.UnleasedNetwork"/>, a network that does not exist.
    /// </summary>
    public static async Task<INetworkSlotLease?> AcquireAsync(INetworkSlots? slots, bool? allowUnleased, CancellationToken ct)
    {
        if (slots is not null) return await slots.LeaseAsync(ct);
        if (allowUnleased ?? AgentRunProfile.AllowUnleasedForTests) return null;
        throw new InvalidOperationException(
            "The Docker executor has no slot network source (INetworkSlots); refusing to start an agent container on a shared network.");
    }
}

/// <summary>
/// A fixed pool of compose-declared networks <c>aiboard-slot-01</c>..<c>16</c> (docker-compose.yml). A slot is leased with a
/// lock file opened <see cref="FileShare.None"/>: the OS drops the lock if the worker dies, and it works across several
/// workers on one host. Under the lock one <c>docker network inspect</c> checks the slot is internal, without IPv6, and holds
/// nothing but the services; a leftover agent container of THIS project is removed, any other container makes the slot unusable.
/// No network is created, connected or removed here.
/// </summary>
public sealed class NetworkSlots : INetworkSlots
{
    public const int SlotCount = 16;
    public const string SlotPrefix = "aiboard-slot-";

    /// <summary><c>aiboard-slot-01</c>..<c>aiboard-slot-16</c>.</summary>
    public static IReadOnlyList<string> DefaultSlotNames() =>
        Enumerable.Range(1, SlotCount).Select(i => $"{SlotPrefix}{i.ToString("00", CultureInfo.InvariantCulture)}").ToArray();

    private static readonly string[] DefaultServices =
        [AgentRunProfile.ProxyContainer, AgentRunProfile.ModelGatewayContainer, AgentRunProfile.ToolGatewayContainer];

    private readonly ProjectKey _project;
    private readonly string[] _agentPrefixes;
    private readonly NetworkSlotOptions _options;
    private readonly ProcessRunnerDelegate _run;
    private readonly ILogger<NetworkSlots>? _logger;
    private readonly string[] _slots;
    private readonly string _lockDir;
    private readonly HashSet<string> _services;

    public NetworkSlots(
        ProjectKey project,
        IEnumerable<string> agentContainerPrefixes,
        NetworkSlotOptions? options = null,
        ProcessRunnerDelegate? processRunner = null,
        ILogger<NetworkSlots>? logger = null)
    {
        _project = project;
        _agentPrefixes = agentContainerPrefixes.Select(p => p.Trim().TrimEnd('-')).Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        _options = options ?? new NetworkSlotOptions();
        _run = processRunner ?? ProcessRunner.RunProcessAsync;
        _logger = logger;
        _slots = (_options.SlotNames ?? DefaultSlotNames()).ToArray();
        if (_slots.Length == 0) throw new ArgumentException("At least one slot network is needed.", nameof(options));
        _services = new HashSet<string>(_options.ServiceContainers ?? DefaultServices, StringComparer.Ordinal);
        _lockDir = _options.LockDirectory
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "aiboard", "net-slots");
    }

    public IReadOnlyList<string> SlotNames => _slots;

    public async Task<INetworkSlotLease> LeaseAsync(CancellationToken cancellationToken)
    {
        EnsureLockDirectoryWritable();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Max(0, _options.WaitSeconds));
        var announced = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var index in Enumerable.Range(0, _slots.Length).OrderBy(_ => Random.Shared.Next()))
            {
                var lease = await TryLeaseAsync(index, cancellationToken);
                if (lease is not null) return lease;
            }

            if (DateTime.UtcNow >= deadline)
                throw new EgressUnavailableException(
                    $"Agent isolation is not in place: all {_slots.Length} agent slot networks are in use (or hold a foreign container) " +
                    $"and none freed up within {_options.WaitSeconds} s. The card stays in its column and runs again later. " +
                    "Check: docker ps; docker network ls --filter name=aiboard-slot-");
            if (!announced)
            {
                _logger?.LogInformation("All {Count} agent slot networks are busy; waiting for one to free up", _slots.Length);
                announced = true;
            }
            await Task.Delay(_options.RetryDelay, cancellationToken);
        }
    }

    private bool _lockDirChecked;

    /// <summary>
    /// Once per process: the lock folder exists and can be written. An unwritable folder would make every slot look busy and the run
    /// wait out <c>SlotWaitSeconds</c>; this says what is wrong, with the path, at once.
    /// </summary>
    private void EnsureLockDirectoryWritable()
    {
        if (_lockDirChecked) return;
        try
        {
            Directory.CreateDirectory(_lockDir);
            var probe = Path.Combine(_lockDir, $".write-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            throw Unavailable($"the slot lock folder {_lockDir} cannot be written ({ex.GetType().Name}: {First(ex.Message)}). " +
                              "Give the worker's user write access to it (one OS user per Docker daemon: docs/DockerSandbox.md, Network and limits).");
        }
        _lockDirChecked = true;
    }

    private async Task<INetworkSlotLease?> TryLeaseAsync(int index, CancellationToken ct)
    {
        var network = _slots[index];
        var path = Path.Combine(_lockDir, $"{(index + 1).ToString("00", CultureInfo.InvariantCulture)}.lock");
        FileStream? stream = null;
        try
        {
            try
            {
                stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            }
            catch (IOException) { return null; }                 // held by another run
            catch (UnauthorizedAccessException) { return null; } // Windows reports a just-deleted, still-locked file this way

            if (!await SlotIsUsableAsync(network, ct)) return null;

            var leased = stream;
            stream = null; // ownership moves to the lease
            return new Lease(network, leased);
        }
        finally
        {
            if (stream is not null) await stream.DisposeAsync();
        }
    }

    private async Task<bool> SlotIsUsableAsync(string network, CancellationToken ct)
    {
        var (exit, stdout, stderr) = await Docker(
            ["network", "inspect", network, "--format", "{{.Internal}} {{.EnableIPv6}} {{range .Containers}}{{.Name}} {{end}}"], ct);
        if (exit != 0)
            throw Unavailable($"the slot network {network} does not exist ({First(stderr)}). Fix: {EgressCheck.FixUp}");

        var parts = stdout.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0] != "true")
            throw Unavailable($"the slot network {network} is not internal, so an agent on it would have a route out. " +
                              $"Remove it (docker network rm {network}) and run: {EgressCheck.FixUp}");
        if (parts[1] != "false")
            throw Unavailable($"the slot network {network} has IPv6 enabled. Remove it (docker network rm {network}) and run: {EgressCheck.FixUp}");

        foreach (var name in parts.Skip(2))
        {
            if (_services.Contains(name)) continue;
            if (IsOwnAgentContainer(name))
            {
                // A container of this project that outlived its run (a crashed worker): nobody holds the lock, so it is garbage.
                _logger?.LogWarning("Slot {Slot} holds a leftover agent container {Container}; removing it", network, name);
                var (rc, _, err) = await Docker(["rm", "-f", name], ct);
                if (rc != 0)
                {
                    _logger?.LogWarning("Could not remove leftover container {Container} from {Slot}: {Error}", name, network, First(err));
                    return false;
                }
                continue;
            }
            _logger?.LogWarning("Slot {Slot} holds a container that is not ours ({Container}); not using it", network, name);
            return false;
        }
        return true;
    }

    private bool IsOwnAgentContainer(string name)
    {
        foreach (var prefix in _agentPrefixes)
        {
            foreach (var hash in new[] { _project.ShortHash, _project.LegacyHash })
            {
                if (Regex.IsMatch(name, $"^{Regex.Escape(prefix)}-{Regex.Escape(hash)}-[^ ]+$", RegexOptions.CultureInvariant))
                    return true;
            }
        }
        return false;
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> Docker(string[] args, CancellationToken ct)
    {
        try
        {
            return await _run("docker", args, Directory.GetCurrentDirectory(), 30, ct, agentName: "Slot lease");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw Unavailable($"could not run `docker {args[0]}` ({ex.GetType().Name}: {First(ex.Message)}). Is Docker running? Fix: {EgressCheck.FixUp}");
        }
    }

    private static EgressUnavailableException Unavailable(string reason) => new($"Agent isolation is not in place: {reason}");

    private static string First(string text)
    {
        var line = (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "no output";
        return line.Length > 160 ? line[..160] : line;
    }

    private sealed class Lease(string network, FileStream stream) : INetworkSlotLease
    {
        private FileStream? _stream = stream;
        public string Network { get; } = network;

        public async ValueTask DisposeAsync()
        {
            var s = Interlocked.Exchange(ref _stream, null);
            if (s is not null) await s.DisposeAsync();
        }
    }
}

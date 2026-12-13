using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Worker;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Configuration;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Processing.Steps;
using TaskBoard.Board.Steps;
using TaskBoard.Board.Artifacts;
using TaskBoard.Worker.Validation;

// ── 0. Help check (before any host building) ────────────────────────────────
if (CliDefinitions.ShouldShowHelp(args))
{
    CliDefinitions.PrintHelp();
    return;
}

// Normalise bare boolean flags (e.g. --force) into
// --name=true form so AddCommandLine binds them. Must happen BEFORE every
// downstream consumer (AddCommandLine, ValidateKnownFlags). All downstream
// code uses normalisedArgs instead of args.
var normalisedArgs = CliDefinitions.NormalizeBareBooleanFlags(args);

// ── 1. Pre-parse values needed before the config pipeline is built ───────────
var configFilePath = PreParseArg(normalisedArgs, "--config");
var promptRootArg = PreParseArg(normalisedArgs, "--prompt-root");

// ── 2. Build host with layered configuration ─────────────────────────────────
// Precedence (lowest → highest, later wins):
//   1. EXE-dir defaults     (shipped with the binary)
//   2. cwd/.aiboard/        (appsettings.json: tracked, allowlist only; appsettings.user.json: untracked)
//   3. --config <path>      (explicit operator override)
//   4. environment variables
//   5. CLI args             (highest)
// The content root is the exe dir, so the host's own defaults never read the cwd's appsettings*.json
// (a target repo's file would otherwise be parsed, even though its sources are cleared below).
var exeDir = AppContext.BaseDirectory;
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = exeDir,
});

// Discard the default sources added by CreateApplicationBuilder so we can
// re-add JSON files in the precise order documented above. Env vars and CLI
// are re-added at the end so they remain top-precedence.
builder.Configuration.Sources.Clear();

// Track config sources for diagnostics when required values are missing.
var configSources = new List<string>();
void AddJsonLayer(string path)
{
    builder.Configuration.AddJsonFile(path, optional: true, reloadOnChange: false);
    configSources.Add($"  json   {path}  [{(File.Exists(path) ? "exists" : "missing")}]");
}

builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss ";
});

var envName = builder.Environment.EnvironmentName;
var cwd = Directory.GetCurrentDirectory();

// Layer 1 — EXE-dir defaults (lowest precedence)
AddJsonLayer(Path.Combine(exeDir, "appsettings.json"));
AddJsonLayer(Path.Combine(exeDir, $"appsettings.{envName}.json"));
AddJsonLayer(Path.Combine(exeDir, "appsettings.user.json"));

// Layer 2 — project-tracked config under cwd/.aiboard/
var cwdAiboardDir = Path.Combine(cwd, ".aiboard");

// Repo-tracked config guard (P3-5): runs before the files are loaded, so an invalid or refused file gives
// a clean message and nothing connects with repo-supplied settings. The user file is guarded only when git
// tracks it or does not ignore it.
{
    var trackedProblems = ConfigLayerGuard.Check(Path.Combine(cwdAiboardDir, "appsettings.json"))
        .Concat(ConfigLayerGuard.CheckUserFile(Path.Combine(cwdAiboardDir, "appsettings.user.json"), cwd))
        .ToList();
    if (trackedProblems.Count > 0)
    {
        foreach (var problem in trackedProblems)
            Console.Error.WriteLine(problem);
        Environment.ExitCode = 1;
        return;
    }
}

AddJsonLayer(Path.Combine(cwdAiboardDir, "appsettings.json"));
AddJsonLayer(Path.Combine(cwdAiboardDir, "appsettings.user.json"));

// The cwd's own appsettings*.json is NOT loaded: when cwd is a target repo it belongs to
// that repo's app, and it is repo-controlled. (When cwd == exeDir, layer 1 already loaded it.)

// Layer 4 — explicit operator override via --config (required if specified)
if (configFilePath is not null)
{
    var resolvedConfig = CliDefinitions.ResolvePath(configFilePath);
    builder.Configuration.AddJsonFile(resolvedConfig, optional: false, reloadOnChange: false);
    configSources.Add($"  json   {resolvedConfig}  [--config; required]");
}

// Layer 5 — env vars
builder.Configuration.AddEnvironmentVariables();
configSources.Add("  env    environment variables  [checked]");

// Layer 6 — CLI args (highest precedence)
builder.Configuration.AddCommandLine(normalisedArgs, CliDefinitions.SwitchMappings);
configSources.Add($"  cli    command-line arguments  [{(args.Length == 0 ? "none provided" : $"{args.Length} arg(s)")}]");

// Reject unknown CLI flags loudly. AddCommandLine silently ignores anything
// that doesn't match SwitchMappings, which means a typo like `--validate`
// falls through to whatever Mode is set in appsettings.user.json. example-project hit
// exactly this on v0.0.15 (typed --validate, ran in polling mode). Bail
// before doing anything else so the operator sees the typo and can fix it.
{
    var report = CliDefinitions.ValidateKnownFlags(normalisedArgs);
    if (report.UnknownFlags.Count > 0)
    {
        Console.Error.WriteLine(
            $"Unknown CLI flag(s): {string.Join(", ", report.UnknownFlags)}.");
        foreach (var (typo, suggestion) in report.TypoHints)
            Console.Error.WriteLine($"  Did you mean '{suggestion}' instead of '{typo}'?");
        foreach (var message in report.RemovedFlags.Values)
            Console.Error.WriteLine($"  {message}");
        Console.Error.WriteLine("Run 'aiboard --help' for the full list of recognised flags.");
        Environment.ExitCode = 1;
        return;
    }
}

// ── init: create the board project and record it in the repo. Needs no host, no Docker, no workflow. ──
if (string.Equals(builder.Configuration["Mode"], "init", StringComparison.OrdinalIgnoreCase))
{
    Environment.ExitCode = await InitRunner.RunAsync(builder.Configuration, Console.Out, Console.Error, CancellationToken.None);
    return;
}

// ── 3. Resolve prompt base directory ─────────────────────────────────────────
var promptBaseDir = promptRootArg is not null
    ? CliDefinitions.ResolvePath(promptRootArg)
    : AppContext.BaseDirectory;

// ── 4. Resolve workflow config path from merged configuration ────────────────
var workflowPathRaw = builder.Configuration["WorkflowConfigPath"];
string? workflowPath;
string[] workflowProbed;
if (!string.IsNullOrEmpty(workflowPathRaw))
{
    workflowPath = CliDefinitions.ResolvePath(workflowPathRaw);
    workflowProbed = new[] { workflowPath };
}
else
{
    workflowProbed = new[]
    {
        Path.Combine(Directory.GetCurrentDirectory(), ".aiboard", "workflow.json"),
        Path.Combine(AppContext.BaseDirectory, "workflow.json"),
    };
    workflowPath = Array.Find(workflowProbed, File.Exists);
}

builder.Services.AddSingleton<WorkflowConfig>(serviceProvider =>
{
    var logger = serviceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("WorkflowConfig");

    if (workflowPath is null || !File.Exists(workflowPath))
    {
        throw new InvalidOperationException(
            "Workflow config not found. Probed locations:\n  " +
            string.Join("\n  ", workflowProbed) +
            "\nSet WorkflowConfigPath in appsettings.json, env var, or --workflow-config.");
    }

    logger.LogInformation("Loading workflow config from {WorkflowPath}", workflowPath);
    var workflowJson = File.ReadAllText(workflowPath);
    var config = JsonSerializer.Deserialize<WorkflowConfig>(workflowJson, new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    }) ?? throw new InvalidOperationException("Failed to deserialize workflow config");

    var errors = WorkflowConfigValidator.Validate(config);
    if (errors.Count > 0)
    {
        throw new InvalidOperationException(
            $"Workflow config validation failed:\n{string.Join("\n", errors)}");
    }

    // Normalise legacy single-step states into canonical steps-based model
    config = config.Normalised();

    // Re-validate after normalization to catch any issues introduced by the transform
    var postErrors = WorkflowConfigValidator.Validate(config);
    if (postErrors.Count > 0)
    {
        throw new InvalidOperationException(
            $"Workflow config post-normalization validation failed:\n{string.Join("\n", postErrors)}");
    }

    // Non-fatal audit — surface configurations that are valid but may not match
    // operator intent (e.g. Codex role without an explicit sandbox policy).
    foreach (var warning in WorkflowConfigValidator.Audit(config, ResourceConfig.ProviderCapacities(builder.Configuration)))
    {
        logger.LogWarning("Workflow audit: {Warning}", warning);
    }

    // Set prompt resolution base directory
    config.ConfigDirectory = promptBaseDir;

    return config;
});

// ── 5. Board (the Postgres DB board is the only board) ───────────────────────
// NpgsqlDataSource is registered in the Database section below.
// StartupConfigValidator requires Database:ConnectionString + DbBoard:Project and
// rejects any BoardProvider other than "db" (unset means db).
// Every card this process creates (child tasks from a generation step) is agent-created: its brief seeds no web tools (P3-3, B7).
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [$"{DbBoardOptions.SectionName}:CreatedKind"] = "agent" });
builder.Services.Configure<DbBoardOptions>(builder.Configuration.GetSection(DbBoardOptions.SectionName));
builder.Services.AddSingleton<ITaskBoardClient, DbTaskBoardClient>();
builder.Services.AddSingleton<ICrossReferenceResolver, DbCrossReferenceResolver>();
builder.Services.AddSingleton<ICardDependencyClient, DbCardDependencyClient>();

// Docker image probe — used by ValidationRunner to warn about missing sandbox
// images. Always registers the real probe; if Docker isn't available it
// surfaces a per-image ProbeError that ValidationRunner converts to an Info
// finding (the whole probe pass is wrapped in try/catch as well).
builder.Services.AddSingleton<IDockerImageProbe, DockerImageProbe>();

// ── 6. Agent executor selection ──────────────────────────────────────────────
// Two modes (P3-1b). No mode starts an agent CLI on the host.
// AgentExecutor unset or stub     → all providers mapped to stub (testing/dev)
// AgentExecutor=docker-claude-cli |
//   docker-codex | docker-claude-qwen
//                                  → Docker mode: all three Docker executors are registered,
//                                    `claude-cli` is an alias of docker-claude-cli, and Docker
//                                    must be available (one fail-fast below).
// Invalid values (codex, typos) are refused by StartupConfigValidator before anything runs.
var agentExecutorMode = AgentExecutorMap.NormalizeMode(builder.Configuration["AgentExecutor"]);
var dockerMode = AgentExecutorMap.IsDockerMode(agentExecutorMode);

// Always register StubAgentExecutor (used in stub mode and tests)
builder.Services.AddSingleton<StubAgentExecutor>();

// Whether Docker answers `docker info`; only probed in Docker mode.
var dockerAvailable = dockerMode && await PrerequisiteValidator.IsDockerAvailableAsync();
// Built after config validation (section 7) so an invalid mode is reported by the validator first.
IReadOnlyDictionary<string, Type> executorTypes = new Dictionary<string, Type>();

if (dockerMode)
{
    // Bind legacy `Docker` section first (deprecated; provides defaults when set),
    // then the new `DockerAgents:Claude` section on top so new values win on conflict.
    builder.Services.Configure<DockerClaudeAgentOptions>(
        builder.Configuration.GetSection(DockerClaudeAgentOptions.LegacySectionName));
    builder.Services.Configure<DockerClaudeAgentOptions>(
        builder.Configuration.GetSection(DockerClaudeAgentOptions.SectionName));
    // Claude signs in with a signed run token for the model gateway (P3-b); no host login is ever copied.
    builder.Services.Configure<ModelGatewayOptions>(builder.Configuration.GetSection(ModelGatewayOptions.SectionName));
    // Web tools (P3-3): the tool gateway client (token, seeds, call log) and the step that copies the log into the database.
    builder.Services.Configure<ToolGatewayOptions>(builder.Configuration.GetSection(ToolGatewayOptions.SectionName));
    builder.Services.AddSingleton<ToolGatewayClient>();
    builder.Services.AddSingleton<ToolCallIngest>();
    builder.Services.AddSingleton<DockerClaudeAgentExecutor>();

    // Claude-CLI-on-Qwen executor (provider key: docker-claude-qwen).
    // Same Claude CLI binary as docker-claude-cli but with the endpoint
    // redirected to the local llama-server proxy via env vars + a synthetic
    // ~/.claude.
    builder.Services.Configure<DockerClaudeQwenAgentOptions>(
        builder.Configuration.GetSection(DockerClaudeQwenAgentOptions.SectionName));
    builder.Services.AddSingleton<DockerClaudeQwenMountBuilder>();
    builder.Services.AddSingleton<DockerClaudeQwenAgentExecutor>();

    // Codex-CLI-in-Docker executor (provider key: docker-codex). Sandboxed
    // Codex with --yolo by default — the container itself provides the
    // filesystem isolation that --yolo would normally bypass. Auth comes from
    // the host's ~/.codex/ directory copied into a per-run staging dir.
    builder.Services.Configure<DockerCodexAgentOptions>(
        builder.Configuration.GetSection(DockerCodexAgentOptions.SectionName));
    builder.Services.PostConfigure<DockerCodexAgentOptions>(opts =>
    {
        if (string.IsNullOrEmpty(opts.CredentialPath))
        {
            var credPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
            if (Directory.Exists(credPath))
                opts.CredentialPath = credPath;
        }
    });
    builder.Services.AddSingleton<DockerCodexMountBuilder>();
    builder.Services.AddSingleton<DockerCodexAgentExecutor>();
}

builder.Services.AddSingleton<IAgentExecutorResolver>(sp =>
{
    var executors = new Dictionary<string, IAgentExecutor>(StringComparer.OrdinalIgnoreCase);
    var quotaStore = sp.GetRequiredService<TaskBoard.Board.Quota.PgHarnessQuota>();
    var quotaAccounts = sp.GetRequiredService<TaskBoard.Board.Quota.QuotaAccounts>();
    var quotaLog = sp.GetRequiredService<ILoggerFactory>().CreateLogger<QuotaTrackingExecutor>();
    // P4-4: an agent or polling process takes resource leases around every call. Quota is the OUTER wrapper, the lease the inner
    // one, so a quota probe keeps its probe slot while it waits for a lease and a rate limit still marks the account on the way out.
    var leaseContext = sp.GetService<ResourceLeaseContext>();
    var resourcePlan = leaseContext is null ? null : sp.GetRequiredService<ResourcePlan>();
    foreach (var (provider, type) in executorTypes)
    {
        var executor = (IAgentExecutor)sp.GetRequiredService(type);
        // P4-3: every Claude and Codex executor (the stub standing in for them too) records usage-window limits.
        // The probe slot lasts as long as the executor may run (its hard timeout), the wait for its first lease, and ten minutes.
        executors[provider] = ResourceLeasing.Wrap(provider, executor, resourcePlan, leaseContext,
            inner => TaskBoard.Board.Quota.QuotaFamily.Of(provider) is { } family
                ? new QuotaTrackingExecutor(inner, family, quotaStore, quotaAccounts, quotaLog, ResourceLeasing.ProbeLease(
                    family == TaskBoard.Board.Quota.QuotaFamily.Codex
                        ? sp.GetRequiredService<IOptions<DockerCodexAgentOptions>>().Value.TimeoutSeconds
                        : sp.GetRequiredService<IOptions<DockerClaudeAgentOptions>>().Value.TimeoutSeconds,
                    resourcePlan?.FirstWait ?? TimeSpan.Zero))
                : inner);
    }
    return new AgentExecutorResolver(executors);
});

// Pre-flight config validation — flags missing DbBoard/Database keys and unsupported BoardProvider
// before project key resolution would throw with a less-informative message. Uses a temporary
// console logger since the host isn't built yet.
{
    // Dispose the factory (flushes the console logger's queue) BEFORE exiting, or the errors are lost.
    bool configOk;
    using (var preHostLoggerFactory = LoggerFactory.Create(b =>
    {
        b.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });
    }))
    {
        var preHostLogger = preHostLoggerFactory.CreateLogger("Config");
        var findings = StartupConfigValidator.Validate(builder.Configuration);
        configOk = StartupConfigValidator.LogAndMaybeExit(findings, preHostLogger);
    }
    if (!configOk)
        Environment.Exit(1);
}

// Project key: scopes all run-data DB rows and Docker container names to this
// project so multiple projects can share one Postgres instance.
// Resolved eagerly so any missing required config fails fast at startup
// (before the host starts and before any rows could be written without a project).
{
    var dbBoardOpts = builder.Configuration.GetSection(DbBoardOptions.SectionName).Get<DbBoardOptions>();
    var project = ProjectKey.FromOptions(dbBoardOpts);
    builder.Services.AddSingleton(project);
}

// Generate agent identity for this process instance
var agentIdentity = AgentIdentity.Generate();
builder.Services.AddSingleton(agentIdentity);

// Graceful shutdown coordinator — shared across runners and the Ctrl+C signal handler
// First Ctrl+C sets IsShutdownRequested (finish current work, then exit)
// Second Ctrl+C cancels the main CancellationToken for hard abort
var shutdownCoordinator = new ShutdownCoordinator();
builder.Services.AddSingleton(shutdownCoordinator);

// Per-run check that the internal agent network and the egress proxy are in place (P3-1) and that the proxy and the gateways
// are attached to every agent slot network (P3-6). Real only when agents can run: agent and polling modes, not the stub
// executor. The Docker executors call it before every container.
builder.Services.AddSingleton<IEgressCheck>(sp => new EgressCheck(
    enabled: builder.Configuration["Mode"]?.ToLowerInvariant() is "agent" or "polling" && dockerMode,
    logger: sp.GetRequiredService<ILogger<EgressCheck>>(),
    slotNames: NetworkSlots.DefaultSlotNames()));

// One slot network per agent container (P3-6): a file lock per slot, leased around every agent `docker run`.
if (dockerMode) builder.Services.AddNetworkSlots(builder.Configuration);

// Docker-Claude agent options (always registered; defaults used when neither section is set).
// Legacy `Docker` section binds first; new `DockerAgents:Claude` section wins on conflict.
builder.Services.Configure<DockerClaudeAgentOptions>(
    builder.Configuration.GetSection(DockerClaudeAgentOptions.LegacySectionName));
builder.Services.Configure<DockerClaudeAgentOptions>(
    builder.Configuration.GetSection(DockerClaudeAgentOptions.SectionName));
builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<DockerClaudeAgentOptions>>().Value);

// Mount builder: builds workspace/credential mounts for Docker/Claude container execution
builder.Services.AddSingleton<DockerClaudeMountBuilder>();

builder.Services.AddHttpClient("ImageDownloader", client =>
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("TaskBoard-Worker/1.0");
});
builder.Services.AddSingleton<ImageDownloader>();
builder.Services.AddSingleton<TaskFileManager>();

var worktreeBaseRaw = builder.Configuration["WorktreeBasePath"];
var worktreeBasePath = worktreeBaseRaw is not null ? CliDefinitions.ResolvePath(worktreeBaseRaw) : null;
var gitTimeoutSeconds = int.TryParse(builder.Configuration["GitTimeoutSeconds"], out var gts) ? gts : 30;
builder.Services.AddSingleton(sp =>
    new GitWorkspaceManager(sp.GetRequiredService<ILogger<GitWorkspaceManager>>(), worktreeBasePath, gitTimeoutSeconds));

builder.Services.AddSingleton<UpdateFileProcessor>();
// Run log: step output, gate verdicts, notices go to card_event, not board comments.
builder.Services.AddRunLog();
// Rerun redesign Problem 1: deterministic-skip cache gate. Optional dep on
// AgentRunner — registering it here turns on the cache check for every
// single-agent step on every card. Cache misses still pay the executor cost;
// hits skip the executor and reuse the prior step_result.
builder.Services.AddSingleton<RerunCacheGate>();
builder.Services.AddSingleton<DependencyGuard>();
builder.Services.AddSingleton<CandidateExecutor>();
builder.Services.AddSingleton<AgentRunner>();
builder.Services.AddSingleton<MergeRunner>();
builder.Services.AddSingleton<CompletionRunner>();
builder.Services.AddSingleton<PollingRunner>();

// ── Database services (Database:ConnectionString is required; checked by StartupConfigValidator) ──
// The password comes from a file, never from git (docs/WebBoard.md, "Database password"). A password read from a file is
// registered with the redactor, so the secret tripwire guards it in agent output and commits.
TaskBoard.Board.ResolvedDatabase database;
try { database = TaskBoard.Board.DatabaseConnection.Resolve(builder.Configuration, onSecret: SecretRedactor.Register); }
catch (TaskBoard.Board.DatabasePasswordException e)
{
    Console.Error.WriteLine(e.Message);
    Environment.ExitCode = 1;
    return;
}
var dbConnectionString = database.ConnectionString;
AgentRunProfile.ProtectedFile = database.PasswordFile; // the mount guard refuses its folder
builder.Services.AddSingleton(NpgsqlDataSource.Create(dbConnectionString));
builder.Services.AddSingleton<IRunStore, PgRunStore>();
builder.Services.AddSingleton<IDependencyWaitStore, PgDependencyWaitStore>();
builder.Services.AddSingleton<IMetricsStore, PgMetricsStore>();
builder.Services.AddSingleton<MetricsRunner>();

// Steps/attempts/evidence live next to the DB board.
builder.Services.AddSingleton<PgStepStore>();
// The worker registry (V43, display only): one row per agent or polling process.
if (builder.Configuration["Mode"]?.ToLowerInvariant() is "agent" or "polling")
{
    builder.Services.AddSingleton<TaskBoard.Board.Claims.PgWorkers>();
    builder.Services.AddSingleton(sp => new TaskBoard.Board.Claims.WorkerSession(
        new TaskBoard.Board.Claims.WorkerInfo(Guid.NewGuid(), sp.GetRequiredService<ProjectKey>().Id, agentIdentity.DisplayName,
            ResourceConfig.Host(builder.Configuration), System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            builder.Configuration["Mode"]!.ToLowerInvariant(),
            (System.Reflection.Assembly.GetEntryAssembly()?.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "unknown")),
        sp.GetRequiredService<TaskBoard.Board.Claims.PgWorkers>(),
        sp.GetRequiredService<ILogger<TaskBoard.Board.Claims.WorkerSession>>(),
        capabilityProbe: sp.GetRequiredService<ICapabilityProbe>().ProbeAsync));
    builder.Services.AddSingleton<IWorkerCapabilitySource>(sp => new SessionCapabilities(sp.GetRequiredService<TaskBoard.Board.Claims.WorkerSession>()));
}
else
{
    builder.Services.AddSingleton<IWorkerCapabilitySource>(new FixedCapabilities(TaskBoard.Board.Capabilities.WorkerCapabilities.Unknown));
}
// P4-2 capabilities: what this worker can run (config tags + cheap probes), and the selection gates that use it.
builder.Services.Configure<WorkerCapabilityOptions>(builder.Configuration.GetSection(WorkerCapabilityOptions.SectionName));
builder.Services.AddSingleton<IGpuReader, NvidiaSmiGpuReader>(_ => new NvidiaSmiGpuReader());
builder.Services.AddSingleton<ICapabilityProbe>(sp => new CapabilityProbe(
    dockerMode,
    sp.GetRequiredService<WorkflowConfig>().GetAllReferencedProviders(),
    new HarnessImages(
        sp.GetRequiredService<IOptions<DockerClaudeAgentOptions>>().Value.ImageName,
        sp.GetRequiredService<IOptions<DockerCodexAgentOptions>>().Value.ImageName,
        sp.GetRequiredService<IOptions<DockerClaudeQwenAgentOptions>>().Value.ImageName),
    sp.GetRequiredService<IOptions<WorkerCapabilityOptions>>().Value,
    sp.GetRequiredService<IGpuReader>(),
    sp.GetRequiredService<ILogger<CapabilityProbe>>()));
builder.Services.AddSingleton<CapabilityGate>(sp => new CapabilityGate(sp.GetRequiredService<WorkflowConfig>(), sp.GetRequiredService<IWorkerCapabilitySource>(), sp.GetRequiredService<IQuotaGate>()));
builder.Services.AddSingleton<TaskBoard.Board.Claims.PgCardClaims>();
// P4-3 quota: account labels from config, the quota rows, the owner's decisions, and the hold rule the poller asks.
builder.Services.AddSingleton(TaskBoard.Board.Quota.QuotaAccounts.FromConfiguration(builder.Configuration));
builder.Services.AddSingleton<TaskBoard.Board.Quota.PgHarnessQuota>();
builder.Services.AddSingleton<TaskBoard.Board.Quota.PgQuotaDecisions>();
// P4-4 resource leases (V46): the Claude and Codex caps, the local-model slot and the GPU, counted in the database across processes.
// Only a process that runs real agents takes leases (Docker executor mode): the stub executor takes none and is never gated by them (M5),
// so a development worker with the stub cannot use up or wait on the real Claude slots. The ResourceLeasingExecutor wraps each executor in the resolver below.
if (ResourceConfig.TakesLeases(builder.Configuration["Mode"], dockerMode))
{
    builder.Services.AddSingleton<TaskBoard.Board.Resources.IResourceStore, TaskBoard.Board.Resources.PgResourceStore>();
    builder.Services.AddSingleton(sp => ResourceConfig.Resolve(
        builder.Configuration, sp.GetRequiredService<TaskBoard.Board.Quota.QuotaAccounts>(),
        sp.GetRequiredService<WorkflowConfig>().GetAllReferencedProviders()));
    builder.Services.AddSingleton<IGpuUsageReader, NvidiaSmiReader>();
    builder.Services.AddSingleton(sp => new GpuSignalPublisher(
        sp.GetRequiredService<TaskBoard.Board.Resources.IResourceStore>(),
        sp.GetRequiredService<IGpuUsageReader>(),
        new GpuSignalOptions { BusyUtilizationPercent = sp.GetRequiredService<ResourcePlan>().GpuBusyPercent },
        sp.GetRequiredService<ResourcePlan>().Host,
        sp.GetRequiredService<AgentIdentity>().DisplayName,
        sp.GetRequiredService<ILogger<GpuSignalPublisher>>()));
    builder.Services.AddSingleton(sp => new ResourceLeaseKeeper(
        sp.GetRequiredService<TaskBoard.Board.Resources.IResourceStore>(),
        ResourceLeaseTiming.ForClaimLease(TaskBoard.Board.Claims.PgCardClaims.DefaultLease),
        sp.GetRequiredService<ILogger<ResourceLeaseKeeper>>()));
    builder.Services.AddSingleton(sp =>
    {
        var plan = sp.GetRequiredService<ResourcePlan>();
        return new ResourceLeaseContext(
            sp.GetRequiredService<TaskBoard.Board.Resources.IResourceStore>(),
            sp.GetRequiredService<ResourceLeaseKeeper>(),
            ResourceLeaseTiming.ForClaimLease(TaskBoard.Board.Claims.PgCardClaims.DefaultLease),
            sp.GetRequiredService<ProjectKey>().Id, plan.Host, plan.FirstWait,
            () => AgentRunProfile.WorkerId,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("ResourceLeases"),
            sp.GetRequiredService<GpuSignalPublisher>());
    });
}
builder.Services.AddSingleton<IQuotaGate, QuotaGateService>();
// The ordered gate chain the poller asks: capability, then quota, then resources (P4-4; only a process that takes leases).
builder.Services.AddSingleton(sp =>
{
    var gates = new List<ISelectionGate> { sp.GetRequiredService<CapabilityGate>(), new QuotaSelectionGate(sp.GetRequiredService<IQuotaGate>()) };
    if (sp.GetService<ResourceLeaseContext>() is { } leases)
    {
        var plan = sp.GetRequiredService<ResourcePlan>();
        gates.Add(new ResourceSelectionGate(
            sp.GetRequiredService<TaskBoard.Board.Resources.IResourceStore>(), sp.GetRequiredService<WorkflowConfig>(),
            plan.For, plan.Defs.Select(d => d.Name).ToList(), plan.Host, leases.Gpu,
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("ResourceGate"), sp.GetRequiredService<TaskBoard.Board.Quota.QuotaAccounts>(),
            sp.GetRequiredService<IQuotaGate>(), sp.GetRequiredService<IWorkerCapabilitySource>()));
    }
    return new SelectionGates(gates);
});
// Agent output about a card (design, reviews) lives in card sections; the description is the owner's brief.
builder.Services.AddSingleton<TaskBoard.Board.Sections.ICardSections, TaskBoard.Board.Sections.PgCardSections>();
// After a takeover (and at startup), remove the dead worker's containers. Registered in every mode, stub included: step checks
// (aiboard-chk-*) run in Docker whatever the agent executor is. A host without Docker logs one warning and goes on.
builder.Services.AddSingleton<IContainerReaper>(sp => new DockerContainerReaper(
    sp.GetRequiredService<ProjectKey>(),
    [
        sp.GetRequiredService<IOptions<DockerClaudeAgentOptions>>().Value.ContainerNamePrefix,
        sp.GetRequiredService<IOptions<DockerCodexAgentOptions>>().Value.ContainerNamePrefix,
        sp.GetRequiredService<IOptions<DockerClaudeQwenAgentOptions>>().Value.ContainerNamePrefix,
    ],
    sp.GetRequiredService<ILogger<DockerContainerReaper>>(),
    registry: sp.GetService<TaskBoard.Board.Claims.PgWorkers>()));
builder.Services.AddSingleton<CardClaimGuard>();
builder.Services.AddSingleton<ICardClaimGuard>(sp => sp.GetRequiredService<CardClaimGuard>());
// LISTEN holds a connection for the whole run: give it its own non-pooled data source.
builder.Services.AddSingleton(sp => new TaskBoard.Board.Clients.Db.PgBoardChanges(
    NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(dbConnectionString) { Pooling = false }.ConnectionString),
    sp.GetRequiredService<ILogger<TaskBoard.Board.Clients.Db.PgBoardChanges>>()));
builder.Services.AddSingleton<TaskBoard.Board.Questions.PgQuestionStore>();
builder.Services.AddSingleton<QuestionRecorder>();
builder.Services.AddSingleton(new FileArtifactStore(FileArtifactStore.ResolveRoot(builder.Configuration[FileArtifactStore.SectionKey])));
var stepLoopOptions = builder.Configuration.GetSection(StepLoopOptions.SectionName).Get<StepLoopOptions>() ?? new StepLoopOptions();
builder.Services.AddSingleton(stepLoopOptions);
builder.Services.AddSingleton<StepCheckRunner>();
builder.Services.AddSingleton<StepLoopRunner>();

using var host = builder.Build();
var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Program");
// Docker mode cannot run an agent without a slot source (P3-6): a missing registration stops startup here, not at the first run.
if (dockerMode) _ = host.Services.GetRequiredService<INetworkSlots>();

{
    var resolvedProject = host.Services.GetRequiredService<ProjectKey>();
    logger.LogInformation("Project: {Project} (container tag {Hash})", resolvedProject.Id, resolvedProject.ShortHash);
}

void LogMissingConfig(string requiredKeys)
{
    logger.LogError(
        "Required configuration missing: {Keys}\nConfig sources searched (in precedence order, lowest first):\n{Sources}\n" +
        "Set the value in any of the JSON files above, as an environment variable (use '__' for ':'), or via the matching CLI flag.",
        requiredKeys, string.Join("\n", configSources));
}

// ── 7. Runtime prerequisite validation ───────────────────────────────────────
{
    // Docker mode needs Docker: one fail-fast that names the mode. Build also picks the executor
    // type for every provider name (stub mode: the stub for all of them).
    try
    {
        executorTypes = AgentExecutorMap.Build(agentExecutorMode, dockerAvailable);
    }
    catch (InvalidOperationException ex)
    {
        logger.LogError("{Message}", ex.Message);
        Environment.ExitCode = 1;
        return;
    }

    var config = host.Services.GetRequiredService<WorkflowConfig>();

    // A provider the workflow names but no executor serves would fail card by card (or skip the card
    // silently). Refuse it here.
    var missingProviders = AgentExecutorMap.MissingProviders(config.GetAllReferencedProviders(), executorTypes);
    if (missingProviders.Count > 0)
    {
        logger.LogError(
            "The workflow names provider(s) with no executor in AgentExecutor mode '{Mode}': {Providers}. " +
            "Available: {Available}.",
            agentExecutorMode, string.Join(", ", missingProviders),
            string.Join(", ", executorTypes.Keys.Order(StringComparer.OrdinalIgnoreCase)));
        Environment.ExitCode = 1;
        return;
    }

    // D19: API-key auth isn't built for Claude and Codex, so apiKey is only for workflows that run local Qwen.
    if (StartupConfigValidator.HarnessAuthProblem(builder.Configuration, agentExecutorMode, config.GetAllReferencedProviders()) is { } harnessAuthProblem)
    {
        logger.LogError("{Message}", harnessAuthProblem);
        Environment.ExitCode = 1;
        return;
    }

    var prereqErrors = await PrerequisiteValidator.ValidateAsync(
        config, new HashSet<string>(executorTypes.Keys, StringComparer.OrdinalIgnoreCase), promptBaseDir);

    if (prereqErrors.Count > 0)
    {
        logger.LogError(
            "Prerequisite validation failed:\n{Errors}",
            string.Join("\n", prereqErrors));
        Environment.ExitCode = 1;
        return;
    }

    logger.LogInformation("All prerequisites validated successfully");
    logger.LogInformation("Agent executor mode: {Mode}. Providers: {Providers}",
        agentExecutorMode,
        string.Join(", ", executorTypes.Where(p => p.Key != "stub").OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => $"{p.Key} -> {p.Value.Name}")));

    // Check for orphaned aiboard-* containers from prior crashed runs. Agent and polling workers sweep first (see the mode
    // dispatch below) and look afterwards, so the warning never lists containers the sweep is about to remove.
    if (builder.Configuration["Mode"]?.ToLowerInvariant() is not ("agent" or "polling"))
        await WarnAboutOrphanedContainersAsync(logger);

    var (pgOk, pgError) = await PrerequisiteValidator.ValidatePostgresAsync(dbConnectionString, database: database);
    if (!pgOk)
    {
        logger.LogError("PostgreSQL connection failed: {Error}", pgError);
        Environment.ExitCode = 1;
        return;
    }
    logger.LogInformation("PostgreSQL connection verified");

    // A project that is not on the board would be polled forever, empty: refuse (agent, polling, diagnose).
    if (builder.Configuration["Mode"]?.ToLowerInvariant() is "agent" or "polling" or "diagnose")
    {
        var missing = await ProjectGuard.CheckAsync(
            host.Services.GetRequiredService<NpgsqlDataSource>(),
            host.Services.GetRequiredService<ProjectKey>(), CancellationToken.None);
        if (missing is not null)
        {
            logger.LogError("{Message}", missing);
            Environment.ExitCode = 1;
            return;
        }
    }

    // Claude auth (P3-b, D24): a workflow that names a Claude provider needs a valid claude.env (read only by the model
    // gateway; checked and registered for redaction here) and a valid run-token key. A docker-codex-only or Qwen-only
    // workflow starts without them. Agent and polling modes only (metrics, diagnose, validation and init never start an agent).
    if (builder.Configuration["Mode"]?.ToLowerInvariant() is "agent" or "polling" && dockerMode
        && ModelGatewayStartup.UsesClaude(config))
    {
        try
        {
            var tokenPath = ClaudeTokenFile.DefaultPath();
            ClaudeTokenFile.Load(tokenPath);
            ModelGatewayKey.Load();
            logger.LogInformation("Claude auth: model gateway (token file {Path}; agents get signed run tokens)", tokenPath);
            // Web tools (P3-3): a workflow with a tool role needs the tool-token key too.
            if (config.Roles.Values.Any(r => r.Tools is { Any: true }))
            {
                ToolsKey.Load();
                logger.LogInformation("Web tools: the tool gateway issues per-run tool tokens (key {Path})", ToolsKey.DefaultPath());
            }
        }
        catch (AgentEnvironmentUnavailableException ex)
        {
            logger.LogError("{Message}", ex.Message);
            Environment.ExitCode = 1;
            return;
        }
    }
}

logger.LogInformation("Agent identity: {AgentName}", agentIdentity.DisplayName);

// ── Diagnostic: dump resolved configuration values ──────────────────────────
logger.LogInformation("Content root: {ContentRoot}", builder.Environment.ContentRootPath);
logger.LogInformation("AppContext.BaseDirectory: {BaseDir}", AppContext.BaseDirectory);
if (dockerMode)
{
    var dockerOpts = host.Services.GetRequiredService<IOptions<DockerClaudeAgentOptions>>().Value;
    logger.LogInformation(
        "DockerClaudeAgentOptions: ImageName={Image}, Network={Network}, MemoryLimit={Memory}",
        dockerOpts.ImageName, $"{NetworkSlots.SlotPrefix}01..{NetworkSlots.SlotCount} (one per container)", dockerOpts.MemoryLimit);
}
if (agentExecutorMode == "docker-claude-qwen")
{
    var cqOpts = host.Services.GetRequiredService<IOptions<DockerClaudeQwenAgentOptions>>().Value;
    logger.LogInformation(
        "DockerClaudeQwenAgentOptions: ImageName={Image}, Network={Network}, ProviderBaseUrl={Url}, ModelName={Model}, AttributionHeader={Attr}, NonessentialTraffic={Ness}",
        cqOpts.ImageName, $"{NetworkSlots.SlotPrefix}01..{NetworkSlots.SlotCount} (one per container)",
        cqOpts.ProviderBaseUrl, cqOpts.ModelName,
        cqOpts.DisableAttributionHeader ? "off" : "on",
        cqOpts.DisableNonessentialTraffic ? "off" : "on");
    logger.LogInformation(
        "Claude→Qwen executor registered. The agent reaches the local model through the egress proxy, which must be " +
        "attached to 'llm-net' (start the local-llm compose project, then `pwsh scripts/egress-proxy.ps1 up`).");
}

// ── 8. Resolve shared runtime parameters from merged configuration ───────────
// The board is the DB project: --board-id defaults to DbBoard:Project and must match it when given.
var dbProject = builder.Configuration[$"{DbBoardOptions.SectionName}:Project"]!;
var boardId = builder.Configuration["BoardId"] ?? dbProject;
if (!string.Equals(boardId, dbProject, StringComparison.Ordinal))
{
    logger.LogError(
        "--board-id '{BoardId}' does not match DbBoard:Project '{Project}'. The worker serves only DbBoard:Project; " +
        "pass the same value or omit --board-id.", boardId, dbProject);
    Environment.ExitCode = 1;
    return;
}

var workspacePathRaw = builder.Configuration["AgentWorkspacePath"];
var workspacePath = workspacePathRaw is not null ? CliDefinitions.ResolvePath(workspacePathRaw) : null;

// ── 9. Mode dispatch ─────────────────────────────────────────────────────────
var mode = builder.Configuration["Mode"]?.ToLowerInvariant();

// The worker registry (V43): this process shows up on the Workers screen. Display only. Disposed (state "stopped") before
// the host, on every way out of this method. A failed write never stops the worker.
await using var workerRegistration = mode is "agent" or "polling" ? host.Services.GetRequiredService<TaskBoard.Board.Claims.WorkerSession>() : null;
if (workerRegistration is not null)
{
    await workerRegistration.StartAsync();
    shutdownCoordinator.ShutdownRequested += () => _ = workerRegistration.MarkStoppingAsync();
    // Every container this process starts carries its worker id (the sweep leaves containers of workers this database does not know).
    AgentRunProfile.WorkerId = workerRegistration.WorkerId;
    // P4-4 (Docker mode only): write this worker's resources (an explicit Resources:*:Capacity overwrites; a default or a legacy alias only creates the row) and drop
    // leases that ran out long ago. A capacity that changes an existing row is announced with both numbers (A4).
    if (dockerMode)
    {
        var resourceStore = host.Services.GetRequiredService<TaskBoard.Board.Resources.IResourceStore>();
        var resourcePlan = host.Services.GetRequiredService<ResourcePlan>();
        foreach (var r in await resourceStore.UpsertAsync(resourcePlan.Defs, agentIdentity.DisplayName, CancellationToken.None))
        {
            if (r.CapacityChanged)
                logger.LogWarning(
                    "Resource '{Resource}' capacity changed from {Previous} to {Now} (previous writer: {Writer}). Another worker with a different Resources:* setting will change it back when it starts.",
                    r.Name, r.PreviousCapacity, resourcePlan.Defs.First(d => d.Name == r.Name).Capacity, r.PreviousWriter ?? "unknown");
        }
        logger.LogInformation("Resources on host {Host}: {Resources}", resourcePlan.Host,
            string.Join(", ", resourcePlan.Defs.Select(d => $"{d.Name}={d.Capacity}")));
        try { await resourceStore.CleanupAsync(CancellationToken.None); }
        catch (Exception ex) { logger.LogWarning(ex, "Could not remove old resource leases"); }
    }
    // Remove containers of dead workers whose card has no live claim (W5, B2). Best effort; Docker may not be there at all.
    await host.Services.GetRequiredService<IContainerReaper>().SweepAsync(CancellationToken.None);
    if (dockerMode) await WarnAboutOrphanedContainersAsync(logger);
}

// P3-2: untrusted runs use a fresh worktree each; delete leftovers (a crash, a failed removal, a kept secret-leak worktree) after 24 h.
if (mode is "agent" or "polling" && !string.IsNullOrWhiteSpace(workspacePath))
{
    var swept = await host.Services.GetRequiredService<GitWorkspaceManager>()
        .SweepStaleUntrustedWorktreesAsync(workspacePath, TimeSpan.FromHours(24), CancellationToken.None);
    if (swept > 0)
        logger.LogInformation("Removed {Count} stale untrusted worktree(s)", swept);
}

// P3-3: call logs the tool gateway still holds for runs whose worker died before collecting them. Best effort, never fatal.
if (mode is "agent" or "polling" && dockerMode && host.Services.GetRequiredService<WorkflowConfig>().Roles.Values.Any(r => r.Tools is { Any: true })
    && host.Services.GetService<ToolGatewayClient>() is not null)
{
    try
    {
        await ActivatorUtilities.CreateInstance<ToolLogSweep>(host.Services).RunAsync(CancellationToken.None);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        logger.LogWarning(ex, "The tool gateway's leftover call logs could not be collected");
    }
}

if (mode == "agent")
{
    var cardId = builder.Configuration["CardId"];
    if (string.IsNullOrWhiteSpace(cardId))
    {
        LogMissingConfig("CardId (or --card-id) — required for agent mode");
        Environment.ExitCode = 1;
        return;
    }


    if (string.IsNullOrWhiteSpace(workspacePath))
    {
        LogMissingConfig("AgentWorkspacePath (or --workspace) — required for agent mode");
        Environment.ExitCode = 1;
        return;
    }

    using var scope = host.Services.CreateScope();

    logger.LogInformation("Agent mode: card={CardId} board={BoardId} workspace={Workspace}",
        cardId, boardId, workspacePath);

    // Determine dispatch: fetch card to check if it's in a system_merge state
    var boardClientInstance = scope.ServiceProvider.GetRequiredService<ITaskBoardClient>();
    var workflowConfigInstance = scope.ServiceProvider.GetRequiredService<WorkflowConfig>();
    var boardCards = await boardClientInstance.GetBoardCardsAsync(boardId, CancellationToken.None, workflowConfigInstance.GetPollingExcludedColumnNames());
    var targetCard = boardCards.FirstOrDefault(c => c.Id == cardId);

    // Allow --state override for manual dispatch when filter-based resolution is insufficient
    var stateOverride = builder.Configuration["StateOverride"];

    AgentRunResult result;
    var cardState = stateOverride is not null
        ? workflowConfigInstance.States.GetValueOrDefault(stateOverride)
        : (targetCard is not null ? workflowConfigInstance.ResolveState(targetCard) : null);
    // Claim the card like polling does, so a polling worker can't run it at the same time.
    // A card never runs unclaimed.
    var claimGuard = scope.ServiceProvider.GetRequiredService<ICardClaimGuard>();
    if (targetCard is null)
    {
        logger.LogError("Card {CardId} was not found on board {BoardId}; nothing to run.", cardId, boardId);
        Environment.ExitCode = 1;
        return;
    }
    // P4-2 (A3): a worker that lacks what the card needs refuses, and says what is missing. Quota and resources are not checked here.
    // The quota view is read once so a card whose provider is out is judged against the fallback it would run on.
    if (cardState is not null) await scope.ServiceProvider.GetRequiredService<IQuotaGate>().RefreshAsync(CancellationToken.None);
    if (cardState is not null
        && scope.ServiceProvider.GetRequiredService<CapabilityGate>().Refusal(cardId, cardState, targetCard) is { } refusal)
    {
        logger.LogError("{Refusal}", refusal);
        Environment.ExitCode = 1;
        return;
    }
    try
    {
        result = await claimGuard.RunAsync(targetCard, cardState, RunDirectAsync, CancellationToken.None);
    }
    catch (RateLimitException rateLimitEx)
    {
        logger.LogWarning(rateLimitEx,
            "Agent rate limited for card {CardId}. The card stays in its column. " +
            "Retry when the rate-limit window resets.",
            cardId);
        return;
    }
    catch (AgentEnvironmentUnavailableException tokenEx)
    {
        logger.LogError(tokenEx,
            "The agent environment is unusable for card {CardId} (Claude token file or egress proxy). The card stays in its column. " +
            "Fix it as the message says and run again.",
            cardId);
        return;
    }

    // P4-2: quota changed and nothing here can run the card. Nothing ran; say so and fail the command (polling just defers the card).
    if (DirectRunOutcome.NotRun(result, out var notRunReason))
    {
        logger.LogError("Card {CardId} was not run: {Reason}", cardId, notRunReason);
        Environment.ExitCode = DirectRunOutcome.ExitCode(result) ?? 1;
        return;
    }

    logger.LogInformation("Agent run complete: outcome={Outcome}, error={ErrorDetail}",
        result.Outcome, result.ErrorDetail ?? "(none)");
    return;

    async Task<AgentRunResult> RunDirectAsync(CancellationToken runCt)
    {
        AgentRunResult result;
        if (cardState is not null
            && string.Equals(cardState.GateType, GateTypes.SystemMerge, StringComparison.OrdinalIgnoreCase))
        {
            var mergeRunner = scope.ServiceProvider.GetRequiredService<MergeRunner>();
            result = await mergeRunner.ExecuteAsync(cardId, boardId, workspacePath, runCt);
        }
        else if (cardState is not null
            && string.Equals(cardState.GateType, GateTypes.StepLoop, StringComparison.OrdinalIgnoreCase))
        {
            var stepLoopRunner = scope.ServiceProvider.GetService<StepLoopRunner>()
                ?? throw new InvalidOperationException("step_loop states need BoardProvider=db with Database:ConnectionString.");
            result = await stepLoopRunner.ExecuteAsync(cardId, boardId, workspacePath, runCt);
        }
        else if (cardState is not null
            && string.Equals(cardState.GateType, GateTypes.ChildrenComplete, StringComparison.OrdinalIgnoreCase))
        {
            var completionRunnerInstance = scope.ServiceProvider.GetRequiredService<CompletionRunner>();
            result = await completionRunnerInstance.ExecuteAsync(cardId, boardId, workspacePath, runCt);
        }
        else
        {
            var agentRunner = scope.ServiceProvider.GetRequiredService<AgentRunner>();
            result = await agentRunner.ExecuteAsync(cardId, boardId, workspacePath, runCt);
        }
        return result;
    }
}

if (mode == "polling")
{

    if (string.IsNullOrWhiteSpace(workspacePath))
    {
        LogMissingConfig("AgentWorkspacePath (or --workspace) — required for polling mode");
        Environment.ExitCode = 1;
        return;
    }


    var pollIntervalStr = builder.Configuration["PollIntervalSeconds"];
    var pollInterval = TimeSpan.FromSeconds(
        int.TryParse(pollIntervalStr, out var secs) ? secs : 120);

    // Validate polling-specific config requirements
    var pollingErrors = WorkflowConfigValidator.Validate(
        host.Services.GetRequiredService<WorkflowConfig>(), validatePolling: true);
    if (pollingErrors.Count > 0)
    {
        logger.LogError("Workflow config polling validation failed:\n{Errors}",
            string.Join("\n", pollingErrors));
        Environment.ExitCode = 1;
        return;
    }

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        if (shutdownCoordinator.RequestShutdown())
        {
            // First Ctrl+C — graceful shutdown
            logger.LogWarning(
                "Shutdown requested — finishing current work before exiting. " +
                "Press Ctrl+C again to force quit immediately.");
        }
        else
        {
            // Second Ctrl+C — hard abort
            logger.LogWarning("Force shutdown initiated.");
            cts.Cancel();
        }
    };

    using var scope = host.Services.CreateScope();
    var pollingRunner = scope.ServiceProvider.GetRequiredService<PollingRunner>();

    logger.LogInformation(
        "Polling mode: board={BoardId} workspace={Workspace} interval={Interval}s",
        boardId, workspacePath, pollInterval.TotalSeconds);

    await using var sleepInhibitor = await SystemSleepInhibitor.CreateAsync(logger);
    await pollingRunner.RunAsync(boardId, workspacePath, pollInterval, cts.Token);
    return;
}

if (mode == "validation")
{
    using var scope = host.Services.CreateScope();
    var workflowCfg = scope.ServiceProvider.GetRequiredService<WorkflowConfig>();
    var dockerImageProbe = scope.ServiceProvider.GetRequiredService<IDockerImageProbe>();
    var runnerLogger = scope.ServiceProvider.GetRequiredService<ILogger<ValidationRunner>>();
    // A real check here (the registered one is a no-op outside agent and polling modes).
    var validationRunner = new ValidationRunner(workflowCfg, dockerImageProbe, runnerLogger,
        new EgressCheck(enabled: true, slotNames: NetworkSlots.DefaultSlotNames()), builder.Configuration["AgentExecutor"],
        scope.ServiceProvider.GetRequiredService<ICapabilityProbe>(),
        new TaskBoard.Board.Claims.PgWorkers(scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>()),
        scope.ServiceProvider.GetRequiredService<ProjectKey>().Id);

    var exitCode = await validationRunner.RunAsync(CancellationToken.None);
    Environment.ExitCode = exitCode;
    return;
}

if (mode == "diagnose")
{
    var cardId = builder.Configuration["CardId"];
    if (string.IsNullOrWhiteSpace(cardId))
    {
        LogMissingConfig("CardId (or --card-id) — required for diagnose mode");
        Environment.ExitCode = 1;
        return;
    }

    using var scope = host.Services.CreateScope();
    var boardClient = scope.ServiceProvider.GetRequiredService<ITaskBoardClient>();
    var workflowCfg = scope.ServiceProvider.GetRequiredService<WorkflowConfig>();
    var diagnoseLogger = scope.ServiceProvider.GetRequiredService<ILogger<DiagnoseRunner>>();
    // DependencyGuard is registered unconditionally. CheckAsync is a
    // no-op when DependencyPolicy.Enabled is false.
    var depGuard = scope.ServiceProvider.GetService<DependencyGuard>();
    var diagnoseRunner = new DiagnoseRunner(boardClient, workflowCfg, diagnoseLogger,
        dependencyGuard: depGuard);

    var exitCode = await diagnoseRunner.RunAsync(cardId, CancellationToken.None);
    Environment.ExitCode = exitCode;
    return;
}

if (mode == "metrics")
{
    var cardId = builder.Configuration["CardId"];
    var sinceArg = builder.Configuration["Since"];
    var since = SinceParser.Parse(sinceArg);

    if (sinceArg is not null && since is null)
    {
        logger.LogError(
            "Invalid --since value '{SinceArg}'. Use format <N><unit> where unit is h, d, or w. Example: 7d",
            sinceArg);
        Environment.ExitCode = 1;
        return;
    }

    using var scope = host.Services.CreateScope();
    var metricsRunner = scope.ServiceProvider.GetRequiredService<MetricsRunner>();
    await metricsRunner.RunAsync(cardId, since, CancellationToken.None);
    return;
}

// No recognized mode — show diagnostic + help
LogMissingConfig(
    mode is null
        ? "Mode (or --mode) — must be agent, polling, metrics, validation, diagnose, or init"
        : $"Mode='{mode}' is not recognized — must be agent, polling, metrics, validation, diagnose, or init");
Environment.ExitCode = 1;
CliDefinitions.PrintHelp();

// ── Helpers ──────────────────────────────────────────────────────────────────

static async Task WarnAboutOrphanedContainersAsync(ILogger logger)
{
    var orphanedContainers = await PrerequisiteValidator.DetectOrphanedContainersAsync();
    if (orphanedContainers.Count > 0)
    {
        logger.LogWarning(
            "Found {Count} orphaned aiboard container(s) from prior runs: {Names}. " +
            "These may consume resources. Run 'docker rm -f {JoinedNames}' to clean up.",
            orphanedContainers.Count,
            string.Join(", ", orphanedContainers),
            string.Join(" ", orphanedContainers));
    }
}

static string? PreParseArg(string[] args, string key)
{
    var i = Array.FindIndex(args, a => string.Equals(a, key, StringComparison.OrdinalIgnoreCase));
    return (i >= 0 && i + 1 < args.Length) ? args[i + 1] : null;
}

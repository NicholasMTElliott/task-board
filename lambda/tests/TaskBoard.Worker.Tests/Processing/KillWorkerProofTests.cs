using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using TaskBoard.Board.Steps;
using TaskBoard.Worker.Clients;
using TaskBoard.Worker.Models;
using TaskBoard.Worker.Processing;
using TaskBoard.Worker.Tests.Helpers;
using Xunit.Abstractions;

namespace TaskBoard.Worker.Tests.Processing;

/// <summary>
/// P4-1a slice 0: does "kill a worker mid-step and the job resumes" already hold on today's lease?
///
/// OPT-IN: set <c>AIBOARD_TEST_KILL_PROOF=1</c>. Without it every test here returns at once. Needs a scratch database
/// (<c>pwsh scripts/test-db.ps1 -Name aiboard_p41</c>, <c>TASKBOARD_TEST_PG_DATABASE=aiboard_p41</c>), real Docker with the
/// <c>aiboard-agent-sandbox:latest</c> image, git, and Windows for the suspend scenario. It takes about 3 to 4 minutes,
/// because the claim lease is the product's 2 minutes (not configurable) and every scenario waits it out.
///
/// What runs, per scenario: two real worker processes (the built <c>aiboard</c> binary, <c>--mode polling</c>, stub agent)
/// on one throwaway project, one shared temp git repo with a bare <c>origin</c>, one shared worktree folder.
/// Worker A takes the card; A is then hard-killed (or suspended); worker B takes it over when the lease ends.
/// <list type="bullet">
/// <item><b>step-loop/kill</b>: a step-loop attempt whose check runs in a real <c>aiboard-chk-*</c> container (attempt 1 sleeps
/// 600 s, so the container outlives A). A is killed while the container runs.</item>
/// <item><b>agent-run/kill</b>: a design <c>agent_run</c> held mid-run (claim live, worktree created) by a loopback server that never
/// answers the card's image download. A is killed there.</item>
/// <item><b>step-loop/suspend</b>: as the first, but A is frozen (NtSuspendProcess) past the lease and resumed after B is done. A's
/// DB-visible state must not change after it wakes.</item>
/// </list>
/// A third test (real Docker, in process, lease 4 s) proves the Docker-mode takeover removes the dead worker's container before the
/// new run starts. The worker process itself runs in stub mode, which registers no <c>IContainerReaper</c> (Program.cs: Docker mode
/// only), so only this test can cover the reaper. Existing fake-Docker coverage: <c>CardClaimGuardTests</c>, <c>ContainerReaperTests</c>.
/// </summary>
public class KillWorkerProofTests(ITestOutputHelper output)
{
    private static bool Enabled => Environment.GetEnvironmentVariable("AIBOARD_TEST_KILL_PROOF") == "1";

    /// <summary>The product lease is 2 minutes; renewals run every 40 s. Takeover is bounded by lease + idle wait (+2 s) + margin.</summary>
    private static readonly TimeSpan TakeoverBudget = TimeSpan.FromSeconds(120 + 2 + 30);

    [Fact]
    public async Task KillAndSuspend_TheJobResumesOnTheOtherWorker()
    {
        if (!Enabled) return;
        var tasks = new List<(string Name, Task<string> Work)>
        {
            ("step-loop/kill", Task.Run(() => StepLoopScenarioAsync(suspend: false))),
            ("agent-run/kill", Task.Run(AgentRunKillScenarioAsync)),
        };
        if (OperatingSystem.IsWindows()) tasks.Add(("step-loop/suspend", Task.Run(() => StepLoopScenarioAsync(suspend: true))));
        else output.WriteLine("step-loop/suspend skipped: needs NtSuspendProcess (Windows).");

        try { await Task.WhenAll(tasks.Select(t => t.Work)); } catch { /* reported below, per scenario */ }

        var failures = new List<string>();
        foreach (var (name, work) in tasks)
        {
            if (work.IsCompletedSuccessfully) output.WriteLine($"=== {name}: PASS ===\n{work.Result}");
            else { var m = work.Exception?.GetBaseException().Message ?? "cancelled"; failures.Add($"{name}: {m}"); output.WriteLine($"=== {name}: FAIL ===\n{m}"); }
        }
        Assert.True(failures.Count == 0, string.Join("\n---\n", failures));
    }

    [Fact]
    public async Task Takeover_WithRealDocker_RemovesTheDeadWorkersContainerBeforeTheNewRunStarts()
    {
        if (!Enabled) return;
        await using var rig = await Rig.CreateAsync(withRepo: false);
        var ct = CancellationToken.None;
        var cardId = await rig.Board.CreateCardAsync(new CreateCardRequest("Reaper proof", "x"), ct);
        var id = long.Parse(cardId);
        var card = await rig.Board.GetCardAsync(cardId, ct);
        var state = StepLoopRunnerTests.LoadWorkflow().ResolveState(card);

        var oldName = $"aiboard-run-{rig.Hash}-{id}-{Guid.NewGuid().ToString("N")[..8]}";
        var run = await Exec("docker", "run", "-d", "--name", oldName, "--network", "none", "--entrypoint", "sleep",
            "aiboard-agent-sandbox:latest", "300");
        Assert.True(run.Exit == 0, "docker run failed: " + run.Err);

        // Worker A claims with a 4 s lease and then "dies": nothing renews it.
        var claims = new TaskBoard.Board.Claims.PgCardClaims(rig.Ds);
        var a = await claims.TryClaimAsync(id, card.ColumnId, "token-a", "Dead on HOST", TimeSpan.FromSeconds(4), ct);
        Assert.True(a.Won);
        await Task.Delay(TimeSpan.FromSeconds(5.5)); // lease over; the container was created before B's claim

        var guardLog = new ListLogger<CardClaimGuard>();
        var reaper = new DockerContainerReaper(new ProjectKey(rig.Project), ["aiboard-run", "aiboard-cdx", "aiboard-cq"],
            NullLogger<DockerContainerReaper>.Instance);
        var guard = new CardClaimGuard(claims, new AgentIdentity("Second", "HOST"), guardLog, reaper, TimeSpan.FromSeconds(4));

        var sw = Stopwatch.StartNew();
        bool? existedInBody = null;
        TimeSpan? bodyAt = null;
        var result = await guard.RunAsync(card, state, async _ =>
        {
            bodyAt = sw.Elapsed;
            existedInBody = (await Exec("docker", "ps", "-a", "--filter", "name=" + oldName, "--format", "{{.Names}}")).Out.Contains(oldName);
            return new AgentRunResult(AgentOutcome.COMPLETE, null);
        }, ct);

        output.WriteLine($"takeover to run body: {bodyAt?.TotalMilliseconds:F0} ms; container still present in body: {existedInBody}");
        foreach (var l in guardLog.Lines) output.WriteLine(l);
        Assert.NotNull(existedInBody);
        Assert.False(existedInBody, "the dead worker's container must be gone before the new run's body starts");
        Assert.Contains(guardLog.Lines, l => l.Contains("took over from Dead on HOST"));
        Assert.NotEqual(CardClaimGuard.ClaimedElsewhere, result.ErrorDetail);
    }

    // ── the scenarios ────────────────────────────────────────────────────

    private async Task<string> StepLoopScenarioAsync(bool suspend)
    {
        await using var rig = await Rig.CreateAsync();
        var ct = CancellationToken.None;
        var rep = new StringBuilder();
        void Note(string s) => rep.AppendLine(s);

        var cardId = await rig.Board.CreateCardAsync(new CreateCardRequest("Kill proof step loop", "One file."), ct);
        var id = long.Parse(cardId);
        // Attempt 1 sleeps long (the stub writes "attempt N." into the file); a later attempt passes at once.
        const string check = "if grep -q 'attempt 1[.]' stub-steps/1.txt; then sleep 600; fi; test -f stub-steps/1.txt";
        await rig.Steps.ProposeContractAsync(id,
            [new StepSpec("Add the file", ["shall create stub-steps/1.txt"], check, "", false)], ct);
        await rig.Steps.SetContractStatusAsync(id, "approved", ct);
        await rig.Board.MoveCardToColumnAsync(cardId, "Steps", ct);

        var clock = Stopwatch.StartNew();
        var a = rig.Start("A");
        var (tokenA, nameA) = await rig.WaitClaimAsync(id, notToken: null, TimeSpan.FromSeconds(90));
        Note($"A claimed the card at {clock.Elapsed:mm\\:ss} as '{nameA}'");

        var chk = $"aiboard-chk-{rig.Hash}-{id}-";
        await Until("A's check container", TimeSpan.FromSeconds(90), async () => (await rig.DockerNamesAsync(chk)).Count > 0);
        var attemptsBefore = (await rig.Steps.GetStepsAsync(id, false, ct)).Single().Attempts;
        var aAttempt = Assert.Single(attemptsBefore);
        Note($"A's attempt {aAttempt.N} is '{aAttempt.Status}', commit {aAttempt.CommitSha?[..8]}, container {string.Join(",", await rig.DockerNamesAsync(chk))}");
        var b = rig.Start("B");

        var tKill = clock.Elapsed;
        if (suspend) a.Suspend(); else a.Kill();
        Note($"{(suspend ? "SUSPENDED" : "KILLED")} A at {tKill:mm\\:ss}");

        // B's own log is the signal: a short run can finish and release its claim between two polls of the database.
        await Until("B takes the card over", TakeoverBudget + TimeSpan.FromSeconds(30), () => Task.FromResult(b.Log.Contains("took over from")));
        var tTake = clock.Elapsed;
        var survivors = await rig.DockerNamesAsync(chk);
        Note($"B took the card over {(tTake - tKill).TotalSeconds:F1} s after the {(suspend ? "suspend" : "kill")} (budget {TakeoverBudget.TotalSeconds:F0} s)");
        Assert.True(tTake - tKill <= TakeoverBudget, $"takeover took {(tTake - tKill).TotalSeconds:F1} s, over the {TakeoverBudget.TotalSeconds:F0} s budget");

        await Until("the card reaches Tested", TimeSpan.FromSeconds(240), async () => (await rig.Board.GetCardAsync(cardId, ct)).ColumnId == "Tested");
        var tDone = clock.Elapsed;
        Note($"Card in Tested {(tDone - tKill).TotalSeconds:F1} s after the {(suspend ? "suspend" : "kill")} ({(tDone - tTake).TotalSeconds:F1} s after takeover)");
        Note($"A's check container still present when B took over and finished: {(survivors.Count > 0 ? "YES (" + string.Join(",", survivors) + ")" : "no")}");

        // The job's result.
        var stepsNow = await rig.Steps.GetStepsAsync(id, false, ct);
        foreach (var s in stepsNow)
        {
            Note($"step {s.Label}: " + string.Join("; ", s.Attempts.Select(x => $"#{x.N} {x.Status} {x.CommitSha?[..8]}")));
            Assert.Equal(1, s.Attempts.Count(x => x.Status == StepStatus.Accepted));
        }
        var step1 = stepsNow.Single(s => s.Label == "1");
        Assert.Equal(StepStatus.Accepted, step1.Status);
        var failedByTakeover = step1.Attempts.Single(x => x.N == 1);
        Assert.Equal(StepStatus.Failed, failedByTakeover.Status);
        Assert.Equal(aAttempt.CommitSha, failedByTakeover.CommitSha);

        // Git: one commit per accepted step on the branch, none from A's dead attempt, no duplicates.
        var branch = (await rig.OriginGitAsync("for-each-ref", "--format=%(refname:short)", "refs/heads/aiboard/")).Trim();
        Assert.False(string.IsNullOrEmpty(branch) || branch.Contains('\n'), $"expected one aiboard branch on origin, got '{branch}'");
        var subjects = (await rig.OriginGitAsync("log", "--format=%s", "main.." + branch)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();
        var shas = (await rig.OriginGitAsync("rev-list", "main.." + branch)).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();
        Note("branch commits (newest first): " + string.Join(" | ", subjects));
        Assert.Equal(1, subjects.Count(s => s.StartsWith("Step 1:", StringComparison.Ordinal)));
        Assert.Equal(subjects.Count, subjects.Distinct().Count());
        Assert.DoesNotContain(aAttempt.CommitSha!, shas);

        // The takeover is logged and the unfinished attempt re-queued.
        Assert.Contains($"took over from {nameA}", b.Log);
        Assert.Contains("unfinished attempt from a stopped worker; re-queuing", b.Log);
        Note($"B logged: took over from {nameA}; re-queuing the unfinished attempt");

        if (suspend)
        {
            var before = await rig.SnapshotAsync(id, branch);
            var tResume = clock.Elapsed;
            a.Resume();
            Note($"RESUMED A at {tResume:mm\\:ss} ({(tResume - tKill).TotalSeconds:F0} s after the suspend)");
            await Until("A notices the lost claim", TimeSpan.FromSeconds(60),
                () => Task.FromResult(a.Log.Contains("the claim was lost") || a.Log.Contains("another worker holds the claim")));
            await Task.Delay(TimeSpan.FromSeconds(15)); // let A finish whatever it was going to do
            var after = await rig.SnapshotAsync(id, branch);
            Note("A after waking: " + string.Join(" | ", a.Log.Split('\n').Where(l => l.Contains("claim") || l.Contains("took") || l.Contains("stopped")).Select(l => l.Trim()).Take(6)));
            Assert.Equal(before, after);
            Note("A's DB, card and origin state are identical before and after it woke; B's result stands.");
            var left = await rig.DockerNamesAsync(chk);
            Note($"check containers left after A woke: {(left.Count == 0 ? "none (A removed its own on cancel)" : string.Join(",", left))}");
        }
        return rep.ToString();
    }

    private async Task<string> AgentRunKillScenarioAsync()
    {
        await using var rig = await Rig.CreateAsync();
        using var server = new SlowImageServer();
        var ct = CancellationToken.None;
        var rep = new StringBuilder();
        void Note(string s) => rep.AppendLine(s);

        var cardId = await rig.Board.CreateCardAsync(
            new CreateCardRequest("Kill proof design", $"Design a small thing.\n\n![shot](http://127.0.0.1:{server.Port}/slow.png)\n"), ct);
        var id = long.Parse(cardId);
        await rig.Board.MoveCardToColumnAsync(cardId, "Ready for Design", ct);

        var clock = Stopwatch.StartNew();
        var a = rig.Start("A");
        await Task.WhenAny(server.FirstRequest, Task.Delay(TimeSpan.FromSeconds(90)));
        Assert.True(server.FirstRequest.IsCompleted, "A never reached the card's image download.\n" + a.Log);
        var (tokenA, nameA) = await rig.WaitClaimAsync(id, notToken: null, TimeSpan.FromSeconds(10));
        Note($"A holds the card as '{nameA}', mid-run (image download pending) at {clock.Elapsed:mm\\:ss}");
        var worktrees = await rig.WorktreeDirsAsync();
        Note("worktrees while A runs: " + (worktrees.Count == 0 ? "none" : string.Join(", ", worktrees)));
        var b = rig.Start("B");

        var tKill = clock.Elapsed;
        a.Kill();
        Note($"KILLED A at {tKill:mm\\:ss}");

        await Until("B takes the card over", TakeoverBudget + TimeSpan.FromSeconds(30), () => Task.FromResult(b.Log.Contains("took over from")));
        var tTake = clock.Elapsed;
        Note($"B took the card over {(tTake - tKill).TotalSeconds:F1} s after the kill (budget {TakeoverBudget.TotalSeconds:F0} s)");
        Assert.True(tTake - tKill <= TakeoverBudget, $"takeover took {(tTake - tKill).TotalSeconds:F1} s, over the {TakeoverBudget.TotalSeconds:F0} s budget");

        await Until("the card reaches Designed", TimeSpan.FromSeconds(120), async () => (await rig.Board.GetCardAsync(cardId, ct)).ColumnId == "Designed");
        var tDone = clock.Elapsed;
        Note($"Card in Designed {(tDone - tKill).TotalSeconds:F1} s after the kill ({(tDone - tTake).TotalSeconds:F1} s after takeover)");

        var complete = await rig.ScalarAsync(
            "SELECT count(*) FROM step_result s JOIN agent_run r ON r.project_id = s.project_id AND r.run_id = s.run_id " +
            "WHERE r.project_id = $1 AND r.card_id = $2 AND s.step_name = 'create_design' AND s.outcome = 'COMPLETE'", rig.Project, cardId);
        var runs = await rig.ScalarAsync("SELECT count(*) FROM agent_run WHERE project_id = $1 AND card_id = $2", rig.Project, cardId);
        var open = await rig.ScalarAsync("SELECT count(*) FROM agent_run WHERE project_id = $1 AND card_id = $2 AND completed_at_utc IS NULL", rig.Project, cardId);
        var sections = await rig.ScalarAsync("SELECT count(*) FROM card_section WHERE card_id = $1 AND section_key = 'design'", id);
        Note($"agent_run rows: {runs} (never closed: {open}); COMPLETE create_design results: {complete}; design sections: {sections}");
        Assert.Equal(1L, complete);
        Assert.Equal(1L, sections);
        Assert.Equal(2L, server.Requests); // A's (never answered) and B's

        Assert.Contains($"took over from {nameA}", b.Log);
        Note($"B logged: took over from {nameA}");
        var left = await rig.WorktreeDirsAsync();
        Note("worktrees after B finished: " + (left.Count == 0 ? "none" : string.Join(", ", left)));
        return rep.ToString();
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private static async Task Until(string what, TimeSpan timeout, Func<Task<bool>> condition)
    {
        var end = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < end)
        {
            if (await condition()) return;
            await Task.Delay(500);
        }
        throw new TimeoutException($"Timed out after {timeout.TotalSeconds:F0} s waiting for: {what}");
    }

    internal static async Task<(int Exit, string Out, string Err)> Exec(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var x in args) psi.ArgumentList.Add(x);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await p.WaitForExitAsync(cts.Token);
        return (p.ExitCode, await o, await e);
    }

    private static class Native
    {
        [DllImport("ntdll.dll")] internal static extern int NtSuspendProcess(IntPtr handle);
        [DllImport("ntdll.dll")] internal static extern int NtResumeProcess(IntPtr handle);
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines) Lines.Add($"{logLevel}: {formatter(state, exception)}");
        }
    }

    /// <summary>A loopback HTTP server. The first request is never answered; later ones get a 1x1 PNG.</summary>
    private sealed class SlowImageServer : IDisposable
    {
        private static readonly byte[] Png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private long _requests;
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Port { get; }
        public Task FirstRequest => _first.Task;
        public long Requests => Interlocked.Read(ref _requests);

        public SlowImageServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var c = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = Task.Run(() => HandleAsync(c));
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
        }

        private async Task HandleAsync(TcpClient c)
        {
            using var client = c;
            try
            {
                var stream = client.GetStream();
                var buf = new byte[4096];
                var seen = new StringBuilder();
                while (!seen.ToString().Contains("\r\n\r\n"))
                {
                    var n = await stream.ReadAsync(buf, _cts.Token);
                    if (n == 0) return;
                    seen.Append(Encoding.ASCII.GetString(buf, 0, n));
                }
                var count = Interlocked.Increment(ref _requests);
                if (count == 1)
                {
                    _first.TrySetResult();
                    await Task.Delay(Timeout.Infinite, _cts.Token); // hold until the test ends or the client goes away
                    return;
                }
                var head = $"HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: {Png.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _cts.Token);
                await stream.WriteAsync(Png, _cts.Token);
            }
            catch (Exception) { /* the client went away */ }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
        }
    }

    /// <summary>One worker process (the built <c>aiboard</c> binary, polling, stub agent) with its output captured.</summary>
    private sealed class WorkerProc
    {
        private readonly StringBuilder _log = new();
        private readonly Process _p;
        public string Name { get; }
        public int LogLengthAtResume { get; private set; }

        public WorkerProc(string name, string exe, string cwd, IDictionary<string, string> env, string[] args)
        {
            Name = name;
            var psi = new ProcessStartInfo(exe)
            {
                WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            foreach (var (k, v) in env) psi.Environment[k] = v;
            _p = new Process { StartInfo = psi };
            _p.OutputDataReceived += (_, e) => Append(e.Data);
            _p.ErrorDataReceived += (_, e) => Append(e.Data);
            _p.Start();
            _p.BeginOutputReadLine();
            _p.BeginErrorReadLine();
        }

        private void Append(string? line) { if (line is not null) lock (_log) _log.AppendLine(line); }

        public string Log { get { lock (_log) return _log.ToString(); } }
        public bool HasExited => _p.HasExited;
        public void Kill() { try { _p.Kill(entireProcessTree: true); } catch { /* gone */ } }
        public void Suspend() => Assert.Equal(0, Native.NtSuspendProcess(_p.Handle));
        public void Resume() { LogLengthAtResume = Log.Length; Assert.Equal(0, Native.NtResumeProcess(_p.Handle)); }
    }

    /// <summary>A throwaway project: DB rows, a temp git repo with a bare origin, a shared worktree folder, and its workers.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        public string Project { get; } = "p41-" + Guid.NewGuid().ToString("N")[..10];
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "aiboard-p41-" + Guid.NewGuid().ToString("N")[..8]);
        public string Repo => Path.Combine(Root, "repo");
        public string Origin => Path.Combine(Root, "origin.git");
        public string WorktreeBase => Path.Combine(Root, "worktrees");
        public NpgsqlDataSource Ds { get; private set; } = null!;
        public DbTaskBoardClient Board { get; private set; } = null!;
        public PgStepStore Steps { get; private set; } = null!;
        public string Hash => new ProjectKey(Project).ShortHash;
        private readonly List<WorkerProc> _workers = [];

        public static async Task<Rig> CreateAsync(bool withRepo = true)
        {
            var rig = new Rig();
            rig.Ds = NpgsqlDataSource.Create(TestDatabase.ConnectionString);
            await using (var cmd = rig.Ds.CreateCommand("SELECT 1 FROM task_step LIMIT 1")) await cmd.ExecuteScalarAsync();
            rig.Board = new DbTaskBoardClient(rig.Ds, Options.Create(new DbBoardOptions { Project = rig.Project }), NullLogger<DbTaskBoardClient>.Instance);
            rig.Steps = new PgStepStore(rig.Ds);
            Directory.CreateDirectory(rig.Root);
            if (withRepo)
            {
                Directory.CreateDirectory(rig.Repo);
                await Git(rig.Root, "init", "-q", "--bare", "-b", "main", rig.Origin);
                await Git(rig.Repo, "init", "-q", "-b", "main");
                await Git(rig.Repo, "config", "user.email", "test@example.com");
                await Git(rig.Repo, "config", "user.name", "Test");
                await File.WriteAllTextAsync(Path.Combine(rig.Repo, "README.md"), "hello\n");
                await Git(rig.Repo, "add", ".");
                await Git(rig.Repo, "commit", "-q", "-m", "init");
                await Git(rig.Repo, "remote", "add", "origin", rig.Origin);
                await Git(rig.Repo, "push", "-q", "-u", "origin", "main");
            }
            return rig;
        }

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "workflow.steps.json"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("workflow.steps.json not found above " + AppContext.BaseDirectory);
        }

        public WorkerProc Start(string name)
        {
            var root = RepoRoot();
            var config = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).Parent!.Name; // Debug | Release
            var exe = Path.Combine(root, "lambda", "src", "TaskBoard.Worker", "bin", config, "net10.0", OperatingSystem.IsWindows() ? "aiboard.exe" : "aiboard");
            Assert.True(File.Exists(exe), "The worker binary is missing (build the Worker project): " + exe);
            var env = new Dictionary<string, string>
            {
                ["AgentExecutor"] = "stub",
                ["WorkflowConfigPath"] = Path.Combine(root, "workflow.steps.json"),
                ["Database__ConnectionString"] = TestDatabase.ConnectionString,
                ["DbBoard__Project"] = Project,
                ["WorktreeBasePath"] = WorktreeBase,
                ["Artifacts__Root"] = Path.Combine(Root, "artifacts"),
            };
            var w = new WorkerProc(name, exe, root, env, ["--mode", "polling", "--workspace", Repo, "--project", Project]);
            _workers.Add(w);
            return w;
        }

        public async Task<(string Token, string By)> WaitClaimAsync(long id, string? notToken, TimeSpan timeout)
        {
            var end = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < end)
            {
                await using var cmd = Ds.CreateCommand("SELECT claim_token, claimed_by FROM board_card WHERE card_id = $1 AND claim_expires_utc > NOW()");
                cmd.Parameters.AddWithValue(id);
                await using var r = await cmd.ExecuteReaderAsync();
                if (await r.ReadAsync() && !r.IsDBNull(0) && r.GetString(0) != notToken)
                    return (r.GetString(0), r.IsDBNull(1) ? "unknown" : r.GetString(1));
                await Task.Delay(500);
            }
            var logs = string.Join("\n", _workers.Select(w => $"--- worker {w.Name} ---\n{w.Log}"));
            throw new TimeoutException($"Timed out after {timeout.TotalSeconds:F0} s waiting for a claim on card {id}.\n{logs}");
        }

        public async Task<IReadOnlyList<string>> DockerNamesAsync(string prefix)
        {
            var r = await Exec("docker", "ps", "-a", "--filter", "name=" + prefix, "--format", "{{.Names}}");
            return r.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(n => n.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        }

        public Task<IReadOnlyList<string>> WorktreeDirsAsync()
        {
            var dir = Path.Combine(WorktreeBase, "aiboard");
            IReadOnlyList<string> list = Directory.Exists(dir) ? Directory.GetDirectories(dir).Select(Path.GetFileName).Cast<string>().ToList() : [];
            return Task.FromResult(list);
        }

        public async Task<string> OriginGitAsync(params string[] args)
        {
            var (exit, stdout, stderr) = await GitWorkspaceManager.RunGitAsync(Origin, args, CancellationToken.None);
            Assert.True(exit == 0, stderr);
            return stdout;
        }

        public async Task<object?> ScalarAsync(string sql, params object[] args)
        {
            await using var cmd = Ds.CreateCommand(sql);
            foreach (var a in args) cmd.Parameters.AddWithValue(a);
            return await cmd.ExecuteScalarAsync();
        }

        /// <summary>Everything a stale worker could change, as one comparable string.</summary>
        public async Task<string> SnapshotAsync(long id, string branch)
        {
            var steps = await Steps.GetStepsAsync(id, true, CancellationToken.None);
            var col = (await Board.GetCardAsync(id.ToString(), CancellationToken.None)).ColumnId;
            var tip = (await OriginGitAsync("rev-parse", "refs/heads/" + branch)).Trim();
            var events = await ScalarAsync("SELECT count(*) FROM card_event WHERE card_id = $1", id);
            var comments = await ScalarAsync("SELECT count(*) FROM board_comment WHERE card_id = $1", id);
            var sb = new StringBuilder($"column={col} tip={tip} events={events} comments={comments}");
            foreach (var s in steps)
                sb.Append($"\n step {s.Label} {s.Status} stale={s.Stale}: ")
                  .Append(string.Join(", ", s.Attempts.Select(a => $"{a.Id}/{a.N}/{a.Status}/{a.CommitSha}/{a.CheckStatus}")));
            return sb.ToString();
        }

        private static async Task Git(string cwd, params string[] args)
        {
            Directory.CreateDirectory(cwd);
            var (exit, _, stderr) = await GitWorkspaceManager.RunGitAsync(cwd, args, CancellationToken.None);
            Assert.True(exit == 0, "git " + string.Join(' ', args) + ": " + stderr);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var w in _workers) w.Kill();
            await Task.Delay(500);
            try
            {
                foreach (var n in await DockerNamesAsync($"aiboard-chk-{Hash}-")) await Exec("docker", "rm", "-f", n);
                foreach (var n in await DockerNamesAsync($"aiboard-run-{Hash}-")) await Exec("docker", "rm", "-f", n);
            }
            catch { /* best effort */ }
            try
            {
                await using var cmd = Ds.CreateCommand("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1");
                cmd.Parameters.AddWithValue(Project);
                await cmd.ExecuteNonQueryAsync();
            }
            catch { /* best effort */ }
            await Ds.DisposeAsync();
            foreach (var d in new[] { Root })
            {
                try
                {
                    if (!Directory.Exists(d)) continue;
                    foreach (var f in Directory.EnumerateFiles(d, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
                    Directory.Delete(d, recursive: true);
                }
                catch { /* temp dir */ }
            }
        }
    }
}

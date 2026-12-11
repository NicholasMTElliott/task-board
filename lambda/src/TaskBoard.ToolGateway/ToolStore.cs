using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TaskBoard.RunTokens;

namespace TaskBoard.ToolGateway;

/// <summary>
/// Everything the gateway keeps on its log volume. Per container (one agent container, one token): the seed list, the
/// call log (JSON lines) and the fetched page texts by sha. Per run (the agent run id, shared by role fallbacks): the
/// counters and the URLs the run was granted, so a restart rebuilds the same limits. Names are validated before they
/// become a path.
/// </summary>
public sealed partial class ToolStore
{
    public const int MaxLogExportBytes = 1024 * 1024;
    public const int MaxTextExportBytes = 200 * 1024;

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_-]{0,127}\z")]
    private static partial Regex ContainerPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,128}\z")]
    private static partial Regex RunPattern();

    [GeneratedRegex(@"\A[0-9a-f]{64}\z")]
    private static partial Regex ShaPattern();

    private readonly string _root;
    private readonly string _runs;
    private readonly ConcurrentDictionary<string, RunState> _states = new();

    public ToolStore(string root)
    {
        _root = Path.GetFullPath(root);
        _runs = Path.Combine(_root, "runs");
        Directory.CreateDirectory(_runs);
    }

    public static bool ValidContainer(string? s) => s is not null && ContainerPattern().IsMatch(s);
    public static bool ValidRun(string? s) => s is not null && RunPattern().IsMatch(s) && s.Any(c => c != '.');
    public static bool ValidSha(string? s) => s is not null && ShaPattern().IsMatch(s);

    private string Container(string container, string suffix)
    {
        if (!ValidContainer(container)) throw new ArgumentException("bad container name");
        return Path.Combine(_root, container + suffix);
    }

    /// <summary>True when the log folder accepts a write (the healthcheck).</summary>
    public bool Writable()
    {
        try
        {
            var probe = Path.Combine(_root, ".probe");
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // ---- seeds ----

    /// <summary>Canonicalises, stores and returns the sha. Called by the worker through <c>seed</c> before a container starts.</summary>
    public string WriteSeeds(string container, IEnumerable<string> raw)
    {
        var seeds = ToolToken.CanonicalSeeds(raw);
        WriteAtomic(Container(container, ".seeds"), string.Join('\n', seeds));
        return ToolToken.SeedsHash(seeds);
    }

    public IReadOnlyList<string> ReadSeeds(string container)
    {
        var path = Container(container, ".seeds");
        if (!File.Exists(path)) return [];
        var lines = File.ReadAllText(path).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return ToolToken.CanonicalSeeds(lines);
    }

    // ---- run state ----

    public RunState Run(string run)
    {
        if (!ValidRun(run)) throw new ArgumentException("bad run id");
        return _states.GetOrAdd(run, r => RunState.Load(Path.Combine(_runs, r + ".state"), Path.Combine(_runs, r + ".grants")));
    }

    // ---- log and texts ----

    public void AppendLog(string container, string jsonLine)
    {
        var path = Container(container, ".jsonl");
        File.AppendAllText(path, jsonLine + "\n", new UTF8Encoding(false));
    }

    /// <summary>Stores page text by the sha of its UTF-8 bytes and returns the sha.</summary>
    public string SaveText(string container, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var dir = Container(container, ".d");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, sha + ".txt");
        if (!File.Exists(path)) File.WriteAllBytes(path, bytes);
        return sha;
    }

    // ---- export / ack (what the worker reads) ----

    /// <summary>
    /// Framed export for one container: <c>LOG &lt;n&gt;\n&lt;bytes&gt;\n</c>, then per text <c>TEXT &lt;sha&gt; &lt;n&gt;\n&lt;bytes&gt;\n</c>
    /// (or <c>SKIP &lt;sha&gt;\n</c> when over the cap), then <c>END\n</c>. The log is cut to whole lines within the cap.
    /// </summary>
    public void Export(string container, Stream output)
    {
        var logPath = Container(container, ".jsonl");
        var log = File.Exists(logPath) ? File.ReadAllBytes(logPath) : [];
        if (log.Length > MaxLogExportBytes)
        {
            // Keep the first lines (the start of the run matters most); drop a trailing partial line.
            var cut = Array.LastIndexOf(log, (byte)'\n', MaxLogExportBytes - 1);
            log = cut < 0 ? [] : log[..(cut + 1)];
        }
        WriteFrame(output, $"LOG {log.Length}\n", log);

        var dir = Container(container, ".d");
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.txt").OrderBy(f => f, StringComparer.Ordinal))
            {
                var sha = Path.GetFileNameWithoutExtension(file);
                if (!ValidSha(sha)) continue;
                var info = new FileInfo(file);
                if (info.Length > MaxTextExportBytes) { WriteFrame(output, $"SKIP {sha}\n", []); continue; }
                WriteFrame(output, $"TEXT {sha} {info.Length}\n", File.ReadAllBytes(file));
            }
        }
        output.Write("END\n"u8);
        output.Flush();
    }

    private static void WriteFrame(Stream output, string head, byte[] body)
    {
        output.Write(Encoding.ASCII.GetBytes(head));
        if (body.Length > 0 || head.StartsWith("LOG ", StringComparison.Ordinal) || head.StartsWith("TEXT ", StringComparison.Ordinal))
        {
            output.Write(body);
            output.WriteByte((byte)'\n');
        }
    }

    /// <summary>Deletes the container's files (seeds, log, texts). Run counters stay until pruned.</summary>
    public void Ack(string container)
    {
        TryDelete(Container(container, ".seeds"));
        TryDelete(Container(container, ".jsonl"));
        var dir = Container(container, ".d");
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    /// <summary>Removes files older than <paramref name="maxAge"/> (runs never exported, finished run counters).</summary>
    public int Prune(TimeSpan maxAge, DateTimeOffset now)
    {
        var removed = 0;
        foreach (var path in Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.TopDirectoryOnly).Concat(Directory.EnumerateFiles(_runs)))
        {
            if (path == _runs) continue;
            var written = Directory.Exists(path) ? Directory.GetLastWriteTimeUtc(path) : File.GetLastWriteTimeUtc(path);
            if (now - new DateTimeOffset(written, TimeSpan.Zero) < maxAge) continue;
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true); else File.Delete(path);
                removed++;
            }
            catch (IOException) { }
        }
        _states.Clear();
        return removed;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { }
    }

    internal static void WriteAtomic(string path, string content)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>The counters and grants of one run. Calls are serialised with <see cref="Gate"/>.</summary>
public sealed class RunState
{
    public const int MaxGrants = 5000;

    private readonly string _statePath;
    private readonly string _grantsPath;
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public int Calls { get; set; }
    public int Searches { get; set; }
    public int Fetches { get; set; }
    public bool CapLogged { get; set; }
    public HashSet<string> Grants { get; } = new(StringComparer.Ordinal);

    /// <summary>Containers whose seed list was checked against their token's seedsSha, with the seeds that passed.</summary>
    public Dictionary<string, HashSet<string>> Seeds { get; } = new(StringComparer.Ordinal);

    private RunState(string statePath, string grantsPath) { _statePath = statePath; _grantsPath = grantsPath; }

    public static RunState Load(string statePath, string grantsPath)
    {
        var s = new RunState(statePath, grantsPath);
        try
        {
            if (File.Exists(statePath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(statePath));
                var r = doc.RootElement;
                s.Calls = r.GetProperty("calls").GetInt32();
                s.Searches = r.GetProperty("searches").GetInt32();
                s.Fetches = r.GetProperty("fetches").GetInt32();
                s.CapLogged = r.GetProperty("capLogged").GetBoolean();
            }
            if (File.Exists(grantsPath))
                foreach (var line in File.ReadLines(grantsPath))
                    if (UrlCanonical.IsCanonical(line) && s.Grants.Count < MaxGrants) s.Grants.Add(line);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or IOException or InvalidOperationException)
        {
            // A damaged counter file must not grant a fresh budget: fail closed at the cap.
            s.Calls = int.MaxValue / 2;
        }
        return s;
    }

    public void Save() => ToolStore.WriteAtomic(_statePath,
        JsonSerializer.Serialize(new { calls = Calls, searches = Searches, fetches = Fetches, capLogged = CapLogged }));

    /// <summary>Adds the canonical URLs to the run's grants (new ones are appended to the grants file).</summary>
    public void Grant(IEnumerable<string> urls)
    {
        var fresh = new List<string>();
        foreach (var u in urls)
        {
            if (Grants.Count >= MaxGrants) break;
            if (UrlCanonical.IsCanonical(u) && Grants.Add(u)) fresh.Add(u);
        }
        if (fresh.Count > 0) File.AppendAllLines(_grantsPath, fresh, new UTF8Encoding(false));
    }
}

using System.Text;
using System.Text.Json;

namespace TaskBoard.ModelGateway;

/// <summary>One log entry per request. Never a body, never a token.</summary>
public sealed record LogEntry(
    string Verdict, string? Reason, int Status, string Method, string Path,
    string? Run, long? Card, string? Project, string? Model,
    long RequestBytes, long ResponseBytes, long DurationMs);

/// <summary>
/// JSON-lines request log. Agent-controlled strings (path, model, refused key) are cut to 64 characters and stripped
/// of control characters. The writer is given the secrets it must never print; a line that contains one is replaced.
/// </summary>
public sealed class GatewayLog(TextWriter output, Func<IEnumerable<string>> secrets, TimeProvider clock)
{
    public const int MaxFieldChars = 64;
    private readonly object _gate = new();

    public static string Clean(string? value, int max = MaxFieldChars)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(Math.Min(value.Length, max));
        foreach (var c in value)
        {
            if (sb.Length >= max) break;
            sb.Append(char.IsControl(c) ? ' ' : c);
        }
        return sb.ToString();
    }

    public void Write(LogEntry e)
    {
        var line = JsonSerializer.Serialize(new
        {
            t = clock.GetUtcNow().ToString("O"),
            verdict = Clean(e.Verdict),
            reason = e.Reason is null ? null : Clean(e.Reason, 160),
            status = e.Status,
            method = Clean(e.Method, 16),
            path = Clean(e.Path),
            run = e.Run is null ? null : Clean(e.Run, 96),
            card = e.Card,
            project = e.Project is null ? null : Clean(e.Project),
            model = e.Model is null ? null : Clean(e.Model),
            reqBytes = e.RequestBytes,
            respBytes = e.ResponseBytes,
            ms = e.DurationMs,
        });
        foreach (var secret in secrets())
        {
            if (secret.Length >= 8 && line.Contains(secret, StringComparison.Ordinal))
            {
                line = JsonSerializer.Serialize(new { t = clock.GetUtcNow().ToString("O"), verdict = "log-suppressed", reason = "entry held a secret" });
                break;
            }
        }
        lock (_gate)
        {
            output.WriteLine(line);
            output.Flush();
        }
    }

    public void Info(string message)
    {
        var line = JsonSerializer.Serialize(new { t = clock.GetUtcNow().ToString("O"), msg = Clean(message, 400) });
        lock (_gate) { output.WriteLine(line); output.Flush(); }
    }
}

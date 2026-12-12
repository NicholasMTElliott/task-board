namespace TaskBoard.Worker.Clients;

/// <summary>
/// Process-wide set of secret strings that must never reach a log line, an exception message,
/// a stored result or a commit. <see cref="ClaudeTokenFile.Load"/> registers the setup token.
/// </summary>
/// <remarks>
/// Static on purpose: <see cref="ProcessRunner"/> is static, so its output handlers cannot take an
/// injected instance. Registration is add-only. That is harmless across parallel tests as long as
/// each test uses its own unique fixture token.
/// </remarks>
internal static class SecretRedactor
{
    internal const string Replacement = "[REDACTED]";

    // Secrets shorter than this are never registered: replacing them would mangle ordinary text.
    private const int MinLength = 8;

    private static readonly object Gate = new();
    private static string[] _secrets = [];

    internal static bool HasSecrets => _secrets.Length > 0;

    /// <summary>The registered secrets (a snapshot).</summary>
    internal static IReadOnlyList<string> Secrets => _secrets;

    internal static void Register(string secret)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length < MinLength) return;
        lock (Gate)
        {
            if (Array.IndexOf(_secrets, secret) >= 0) return;
            _secrets = [.. _secrets, secret];
        }
    }

    // Short-lived secrets (one run token per container) are kept in a bounded window so the set does not grow for the
    // life of the worker. The tripwire and the redaction of a run happen while its token is still in the window.
    internal const int RollingWindow = 256;
    private static readonly RollingWindowSet Rolling = new(RollingWindow);

    /// <summary>Registers a per-run secret and forgets the oldest per-run secret beyond <see cref="RollingWindow"/>.</summary>
    internal static void RegisterRolling(string secret)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length < MinLength) return;
        lock (Gate)
        {
            if (Array.IndexOf(_secrets, secret) < 0) _secrets = [.. _secrets, secret];
            foreach (var old in Rolling.Add(secret))
                _secrets = _secrets.Where(s => !string.Equals(s, old, StringComparison.Ordinal)).ToArray();
        }
    }

    /// <summary>
    /// Registers a run token AND its payload and MAC segments (P3-4): the whole-string match alone misses a token pasted without
    /// its <c>aiboard1.</c> prefix.
    /// </summary>
    internal static void RegisterRollingWithSegments(string token)
    {
        RegisterRolling(token);
        var parts = token.Split('.');
        if (parts.Length != 3) return;
        foreach (var segment in parts.Skip(1))
            if (segment.Length >= 16) RegisterRolling(segment);
    }

    /// <summary>The last <c>window</c> distinct values; adding one more returns what fell out. Not thread-safe (the caller locks).</summary>
    internal sealed class RollingWindowSet(int window)
    {
        private readonly Queue<string> _order = new();

        internal IReadOnlyList<string> Add(string value)
        {
            _order.Enqueue(value);
            var evicted = new List<string>();
            while (_order.Count > window)
            {
                var old = _order.Dequeue();
                if (!_order.Contains(old)) evicted.Add(old);
            }
            return evicted;
        }
    }

    internal static string Redact(string text)
    {
        var secrets = _secrets;
        if (secrets.Length == 0 || string.IsNullOrEmpty(text)) return text;
        foreach (var secret in secrets)
            text = text.Replace(secret, Replacement, StringComparison.Ordinal);
        return text;
    }

    /// <summary>
    /// Redacts every string field of a PARSED result. The literal-text pass on stdout cannot see a token that a
    /// JSON escape (<c>s</c>) hides; parsing decodes it, so this pass runs on the decoded strings.
    /// </summary>
    internal static AgentResult Redact(AgentResult r)
    {
        if (!HasSecrets) return r;

        static string? S(string? s) => s is null ? null : Redact(s);
        static IReadOnlyList<string>? L(IReadOnlyList<string>? l) => l?.Select(x => Redact(x)).ToList();

        return r with
        {
            Detail = S(r.Detail),
            ConversationLog = S(r.ConversationLog),
            RequestedSteps = L(r.RequestedSteps),
            Questions = r.Questions?.Select(q => q with
            {
                Question = Redact(q.Question),
                Recommendations = L(q.Recommendations),
                Header = S(q.Header),
                Context = S(q.Context),
                Options = q.Options?.Select(o => o with
                {
                    Label = Redact(o.Label),
                    Description = S(o.Description),
                    Pros = L(o.Pros),
                    Cons = L(o.Cons),
                    Ramifications = S(o.Ramifications),
                    MoveTo = S(o.MoveTo),
                }).ToList(),
                Evidence = q.Evidence?.Select(e => e with { File = Redact(e.File), Caption = S(e.Caption) }).ToList(),
            }).ToList(),
            Scores = r.Scores?.Select(s => s with { Reasoning = S(s.Reasoning) }).ToList(),
            Section = r.Section is null ? null : r.Section with
            {
                Content = S(r.Section.Content),
                OpenQuestions = L(r.Section.OpenQuestions),
                ResolvedDecisions = L(r.Section.ResolvedDecisions),
            },
            // Raw JSON text: if any DECODED string in it holds a secret, drop it rather than store it.
            SectionUpdateJson = r.SectionUpdateJson is not null && JsonHoldsSecret(r.SectionUpdateJson) ? null : r.SectionUpdateJson,
        };
    }

    private static bool JsonHoldsSecret(string json)
    {
        if (Contains(json)) return true;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return ElementHoldsSecret(doc.RootElement);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static bool ElementHoldsSecret(System.Text.Json.JsonElement e) => e.ValueKind switch
    {
        System.Text.Json.JsonValueKind.String => Contains(e.GetString() ?? ""),
        System.Text.Json.JsonValueKind.Array => e.EnumerateArray().Any(ElementHoldsSecret),
        System.Text.Json.JsonValueKind.Object => e.EnumerateObject().Any(p => Contains(p.Name) || ElementHoldsSecret(p.Value)),
        _ => false,
    };

    internal static bool Contains(string text)
    {
        var secrets = _secrets;
        if (secrets.Length == 0 || string.IsNullOrEmpty(text)) return false;
        foreach (var secret in secrets)
            if (text.Contains(secret, StringComparison.Ordinal)) return true;
        return false;
    }
}

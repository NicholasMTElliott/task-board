using Microsoft.Extensions.Configuration;

namespace TaskBoard.Board.Quota;

/// <summary>
/// The account label each quota family uses (P4-3). The label names a login ("claude:subscription", "codex:default"), never
/// holds a credential: no step reads a credential file to find out which account is in use. Config keys
/// <c>Quota:ClaudeAccount</c> and <c>Quota:CodexAccount</c> override the defaults, for example one label per worker when
/// two workers use two Codex logins. The API and the worker read the same keys.
/// </summary>
public sealed class QuotaAccounts(IReadOnlyDictionary<string, string>? labels = null)
{
    public static QuotaAccounts FromConfiguration(IConfiguration config)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Clean(config["Quota:ClaudeAccount"]) is { } c) d[QuotaFamily.Claude] = c;
        if (Clean(config["Quota:CodexAccount"]) is { } x) d[QuotaFamily.Codex] = x;
        return new QuotaAccounts(d);
    }

    public string For(string family) =>
        labels is not null && labels.TryGetValue(family, out var l) ? l : QuotaFamily.DefaultAccount(family);

    private static string? Clean(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        var t = v.Trim();
        return t.Length <= 80 && t.All(ch => !char.IsControl(ch)) ? t : null;
    }
}

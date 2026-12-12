namespace TaskBoard.Board.Quota;

/// <summary>
/// Which quota a provider key draws on (P4-3). Providers of one family share one login and so one quota.
/// A provider with no quota (the local Qwen model, the stub when it stands for nothing) has no family.
/// </summary>
public static class QuotaFamily
{
    public const string Claude = "claude";
    public const string Codex = "codex";

    /// <summary><c>claude</c>, <c>codex</c>, or null for a provider with no quota.</summary>
    public static string? Of(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return Claude; // a role with no provider runs claude-cli
        return provider.Trim().ToLowerInvariant() switch
        {
            "claude-cli" or "docker-claude-cli" => Claude,
            "docker-codex" or "codex" => Codex,
            _ => null,
        };
    }

    /// <summary>Display name: "Claude", "Codex".</summary>
    public static string Display(string family) => family switch
    {
        Claude => "Claude",
        Codex => "Codex",
        _ => family,
    };

    /// <summary>Default account label of a family; <c>Quota:ClaudeAccount</c> / <c>Quota:CodexAccount</c> override it.</summary>
    public static string DefaultAccount(string family) => family switch
    {
        Claude => "claude:subscription",
        Codex => "codex:default",
        _ => family + ":default",
    };
}

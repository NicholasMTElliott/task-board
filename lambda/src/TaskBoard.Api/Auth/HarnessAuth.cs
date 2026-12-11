namespace TaskBoard.Api.Auth;

/// <summary>
/// P3-2 (D19): a Claude or ChatGPT subscription is for one person. While agents may sign in with a subscription
/// (<c>Harness:Auth=subscription</c>, the default), the board refuses to start when more than one person can sign in.
/// <c>Harness:Auth=apiKey</c> lifts the limit; the worker refuses that setting for Claude and Codex until API-key support
/// exists, so a multi-person board can only run local Qwen today. The worker reads the same key separately.
/// </summary>
public static class HarnessAuth
{
    public const string Key = "Harness:Auth";

    public static bool IsApiKey(IConfiguration config)
    {
        var raw = config[Key]?.Trim();
        if (string.IsNullOrEmpty(raw) || raw.Equals("subscription", StringComparison.OrdinalIgnoreCase)) return false;
        if (raw.Equals("apiKey", StringComparison.OrdinalIgnoreCase)) return true;
        throw new InvalidOperationException($"{Key}='{raw}' is not recognized. Accepted values: subscription, apiKey.");
    }

    public static void EnsureAllowed(IConfiguration config, AccessOptions access)
    {
        if (IsApiKey(config)) return;
        var people = access.People();
        if (people.Count > 1)
            throw new InvalidOperationException(
                $"Subscription sign-in (Claude, ChatGPT) is for one person only (D19). This board lets {people.Count} people sign in: " +
                $"{string.Join(", ", people)}. Remove the extra {AccessOptions.SectionName}:AllowedEmails entries, or set {Key}=apiKey " +
                "when no harness uses a subscription (today: only local Qwen).");
    }
}

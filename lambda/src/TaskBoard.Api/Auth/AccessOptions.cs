namespace TaskBoard.Api.Auth;

/// <summary>
/// Cloudflare Access settings. Every API request must carry a valid Access JWT in
/// <c>Cf-Access-Jwt-Assertion</c>, signed by the team's keys, for this application's AUD tag,
/// naming a user in <see cref="AllowedEmails"/>.
/// </summary>
public sealed class AccessOptions
{
    public const string SectionName = "CloudflareAccess";

    /// <summary>Team domain, e.g. <c>myteam.cloudflareaccess.com</c>. Issuer = <c>https://{TeamDomain}</c>.</summary>
    public string TeamDomain { get; init; } = "";

    /// <summary>Application Audience (AUD) tag from the Access application.</summary>
    public string Audience { get; init; } = "";

    /// <summary>
    /// Users allowed in (Access <c>email</c>, or a service token's <c>common_name</c>), case-insensitive.
    /// A second gate behind the Access policy: a valid token for anyone else gets 403.
    /// </summary>
    public string[] AllowedEmails { get; init; } = [];

    /// <summary>
    /// Local development only: user name for requests with no Access JWT. Honoured only when the host
    /// environment is Development, the caller is loopback, the request has no Cloudflare edge headers,
    /// and it carries the dev-login cookie (see <see cref="DevLoginKey"/>).
    /// </summary>
    public string? DevUser { get; init; }

    /// <summary>Optional fixed dev-login key; a random one is generated per run when empty.</summary>
    public string? DevKey { get; init; }

    public string Issuer => "https://" + TeamDomain.Trim().TrimEnd('/').Replace("https://", "", StringComparison.OrdinalIgnoreCase);

    public Uri CertsUri => new(Issuer + "/cdn-cgi/access/certs");

    public bool IsConfigured => !string.IsNullOrWhiteSpace(TeamDomain) && !string.IsNullOrWhiteSpace(Audience);

    public bool IsAllowed(string? name) =>
        !string.IsNullOrEmpty(name) &&
        (AllowedEmails.Contains(name, StringComparer.OrdinalIgnoreCase) ||
         (DevUser is not null && string.Equals(name, DevUser, StringComparison.OrdinalIgnoreCase)));
}

/// <summary>
/// Secret for the Development-only dev login. Visiting <c>/dev-login?key=…</c> sets an HttpOnly,
/// SameSite=Strict cookie; DevUser applies only to requests carrying it. Other local processes
/// (agent containers on the host network, rebinding web pages) don't have it.
/// </summary>
public sealed class DevLoginKey(string value)
{
    public const string CookieName = "aiboard_dev";
    public string Value { get; } = value;

    public bool Matches(string? candidate) =>
        candidate is not null &&
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(candidate), System.Text.Encoding.UTF8.GetBytes(Value));
}

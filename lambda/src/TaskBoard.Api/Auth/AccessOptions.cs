namespace TaskBoard.Api.Auth;

/// <summary>
/// Cloudflare Access settings. Every API request must carry a valid Access JWT in
/// <c>Cf-Access-Jwt-Assertion</c>, signed by the team's keys, for this application's AUD tag.
/// </summary>
public sealed class AccessOptions
{
    public const string SectionName = "CloudflareAccess";

    /// <summary>Team domain, e.g. <c>myteam.cloudflareaccess.com</c>. Issuer = <c>https://{TeamDomain}</c>.</summary>
    public string TeamDomain { get; init; } = "";

    /// <summary>Application Audience (AUD) tag from the Access application.</summary>
    public string Audience { get; init; } = "";

    /// <summary>
    /// Local development only: user name for requests with no Access JWT. Honoured only when
    /// the host environment is Development, the caller is loopback, and the request carries no
    /// Cloudflare edge headers (so a request arriving through the tunnel can never use it).
    /// </summary>
    public string? DevUser { get; init; }

    public string Issuer => "https://" + TeamDomain.Trim().TrimEnd('/').Replace("https://", "", StringComparison.OrdinalIgnoreCase);

    public Uri CertsUri => new(Issuer + "/cdn-cgi/access/certs");

    public bool IsConfigured => !string.IsNullOrWhiteSpace(TeamDomain) && !string.IsNullOrWhiteSpace(Audience);
}

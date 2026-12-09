using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace TaskBoard.Api.Auth;

/// <summary>
/// Validates the Cloudflare Access JWT (<c>Cf-Access-Jwt-Assertion</c>): RS256 signature by a team key,
/// issuer, audience, and lifetime. No token → no identity → 401 from the fallback policy.
/// User name = <c>email</c> claim, or <c>common_name</c> for Access service tokens. The allowlist
/// (<see cref="AccessOptions.AllowedEmails"/>) is enforced by the authorization policy (403).
/// </summary>
public sealed class AccessAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    IOptions<AccessOptions> accessOptions,
    IAccessSigningKeys signingKeys,
    IHostEnvironment environment,
    IServiceProvider services) : AuthenticationHandler<AuthenticationSchemeOptions>(schemeOptions, loggerFactory, encoder)
{
    public const string SchemeName = "CloudflareAccess";
    public const string HeaderName = "Cf-Access-Jwt-Assertion";
    public const string AuthMethodClaim = "aiboard:auth";
    /// <summary>Unix seconds when the validated Access token expires. Absent for the dev cookie. The live stream ends then.</summary>
    public const string ExpClaim = "aiboard:exp";
    public const string DevAuthMethod = "dev-cookie";
    public const string AccessAuthMethod = "access-jwt";

    private static readonly JsonWebTokenHandler TokenHandler = new();

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var opts = accessOptions.Value;
        var token = Request.Headers[HeaderName].FirstOrDefault();

        if (string.IsNullOrEmpty(token))
            return TryDevUser(opts) ?? AuthenticateResult.NoResult();

        if (!opts.IsConfigured)
            return AuthenticateResult.Fail("Cloudflare Access is not configured.");

        TokenValidationResult result;
        try
        {
            result = await ValidateAsync(token, opts, forceRefresh: false);
            if (!result.IsValid && result.Exception is SecurityTokenSignatureKeyNotFoundException)
                result = await ValidateAsync(token, opts, forceRefresh: true); // key rotation
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Signing keys unavailable: fail closed with 401, not a 500.
            Logger.LogError(e, "Could not load Cloudflare Access signing keys");
            return AuthenticateResult.Fail("Signing keys unavailable.");
        }

        if (!result.IsValid)
        {
            Logger.LogWarning("Rejected Access JWT: {Reason}", result.Exception?.GetType().Name ?? "invalid");
            return AuthenticateResult.Fail("Invalid Access token.");
        }

        var name = Claim(result, "email") ?? Claim(result, "common_name");
        if (string.IsNullOrEmpty(name))
            return AuthenticateResult.Fail("Access token has no email or common_name.");

        var exp = result.SecurityToken is { } st ? new DateTimeOffset(DateTime.SpecifyKind(st.ValidTo, DateTimeKind.Utc)).ToUnixTimeSeconds() : (long?)null;
        return Success(name, AccessAuthMethod, exp);
    }

    private async Task<TokenValidationResult> ValidateAsync(string token, AccessOptions opts, bool forceRefresh)
    {
        var keys = await signingKeys.GetKeysAsync(forceRefresh, Context.RequestAborted);
        return await TokenHandler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = opts.Issuer,
            ValidAudience = opts.Audience,
            IssuerSigningKeys = keys,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
        });
    }

    private static string? Claim(TokenValidationResult r, string type) =>
        r.Claims.TryGetValue(type, out var v) ? v?.ToString() : null;

    private static AuthenticateResult Success(string name, string method, long? expUnixSeconds = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, name), new(AuthMethodClaim, method) };
        if (expUnixSeconds is { } exp)
            claims.Add(new Claim(ExpClaim, exp.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return AuthenticateResult.Success(new AuthenticationTicket(
            new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName)), SchemeName));
    }

    private AuthenticateResult? TryDevUser(AccessOptions opts)
    {
        if (string.IsNullOrWhiteSpace(opts.DevUser) || !environment.IsDevelopment())
            return null;
        if (Context.Connection.RemoteIpAddress is not { } ip || !System.Net.IPAddress.IsLoopback(ip))
            return null;
        // Tunnelled requests also arrive from loopback (cloudflared); Cloudflare edge headers mark them.
        if (Request.Headers.ContainsKey("Cf-Ray") || Request.Headers.ContainsKey("Cf-Connecting-Ip"))
            return null;
        var key = services.GetService<DevLoginKey>();
        if (key is null || !key.Matches(Request.Cookies[DevLoginKey.CookieName]))
            return null;
        return Success(opts.DevUser, DevAuthMethod);
    }
}

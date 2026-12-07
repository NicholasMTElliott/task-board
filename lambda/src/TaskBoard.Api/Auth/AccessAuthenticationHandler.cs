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
/// User name = <c>email</c> claim, or <c>common_name</c> for Access service tokens.
/// </summary>
public sealed class AccessAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions,
    ILoggerFactory loggerFactory,
    UrlEncoder encoder,
    IOptions<AccessOptions> accessOptions,
    IAccessSigningKeys signingKeys,
    IHostEnvironment environment) : AuthenticationHandler<AuthenticationSchemeOptions>(schemeOptions, loggerFactory, encoder)
{
    public const string SchemeName = "CloudflareAccess";
    public const string HeaderName = "Cf-Access-Jwt-Assertion";

    private static readonly JsonWebTokenHandler TokenHandler = new();

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var opts = accessOptions.Value;
        var token = Request.Headers[HeaderName].FirstOrDefault();

        if (string.IsNullOrEmpty(token))
            return TryDevUser(opts) ?? AuthenticateResult.NoResult();

        if (!opts.IsConfigured)
            return AuthenticateResult.Fail("Cloudflare Access is not configured.");

        var result = await ValidateAsync(token, opts, forceRefresh: false);
        if (!result.IsValid && result.Exception is SecurityTokenSignatureKeyNotFoundException)
            result = await ValidateAsync(token, opts, forceRefresh: true); // key rotation

        if (!result.IsValid)
        {
            Logger.LogWarning("Rejected Access JWT: {Reason}", result.Exception?.GetType().Name ?? "invalid");
            return AuthenticateResult.Fail("Invalid Access token.");
        }

        var name = Claim(result, "email") ?? Claim(result, "common_name");
        if (string.IsNullOrEmpty(name))
            return AuthenticateResult.Fail("Access token has no email or common_name.");

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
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

    private AuthenticateResult? TryDevUser(AccessOptions opts)
    {
        if (string.IsNullOrWhiteSpace(opts.DevUser) || !environment.IsDevelopment())
            return null;
        if (Context.Connection.RemoteIpAddress is not { } ip || !System.Net.IPAddress.IsLoopback(ip))
            return null;
        // Tunnelled requests also arrive from loopback (cloudflared); Cloudflare edge headers mark them.
        if (Request.Headers.ContainsKey("Cf-Ray") || Request.Headers.ContainsKey("Cf-Connecting-Ip"))
            return null;

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, opts.DevUser)], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}

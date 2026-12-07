using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace TaskBoard.Api.Auth;

/// <summary>Source of the public keys that sign Access JWTs. Swappable in tests.</summary>
public interface IAccessSigningKeys
{
    Task<IReadOnlyList<SecurityKey>> GetKeysAsync(bool forceRefresh, CancellationToken ct);
}

/// <summary>
/// Fetches <c>https://{team}/cdn-cgi/access/certs</c> (JWKS). Cached for an hour; a forced refresh
/// (unknown <c>kid</c>, i.e. key rotation) is allowed at most once a minute.
/// </summary>
public sealed class CloudflareAccessSigningKeys(
    IHttpClientFactory httpFactory,
    IOptions<AccessOptions> options,
    ILogger<CloudflareAccessSigningKeys> logger) : IAccessSigningKeys
{
    public const string HttpClientName = "cloudflare-access-certs";

    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(1);
    private static readonly TimeSpan MinRefreshGap = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private IReadOnlyList<SecurityKey> _keys = [];
    private DateTimeOffset _fetchedAt = DateTimeOffset.MinValue;

    public async Task<IReadOnlyList<SecurityKey>> GetKeysAsync(bool forceRefresh, CancellationToken ct)
    {
        var age = DateTimeOffset.UtcNow - _fetchedAt;
        if (_keys.Count > 0 && age < CacheFor && !(forceRefresh && age > MinRefreshGap))
            return _keys;

        await _lock.WaitAsync(ct);
        try
        {
            age = DateTimeOffset.UtcNow - _fetchedAt;
            if (_keys.Count > 0 && age < CacheFor && !(forceRefresh && age > MinRefreshGap))
                return _keys;

            var json = await httpFactory.CreateClient(HttpClientName).GetStringAsync(options.Value.CertsUri, ct);
            _keys = new JsonWebKeySet(json).GetSigningKeys().ToList();
            _fetchedAt = DateTimeOffset.UtcNow;
            logger.LogInformation("Loaded {Count} Cloudflare Access signing keys", _keys.Count);
            return _keys;
        }
        finally
        {
            _lock.Release();
        }
    }
}

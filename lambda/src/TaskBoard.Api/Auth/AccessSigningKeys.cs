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
/// (unknown <c>kid</c>, i.e. key rotation) is allowed at most once a minute. A failed fetch keeps the
/// last good keys and backs off for 30 s, so an outage at Cloudflare doesn't stall every request.
/// </summary>
public sealed class CloudflareAccessSigningKeys(
    IHttpClientFactory httpFactory,
    IOptions<AccessOptions> options,
    ILogger<CloudflareAccessSigningKeys> logger) : IAccessSigningKeys
{
    public const string HttpClientName = "cloudflare-access-certs";

    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(1);
    private static readonly TimeSpan MinRefreshGap = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private IReadOnlyList<SecurityKey> _keys = [];
    private DateTimeOffset _fetchedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _failedAt = DateTimeOffset.MinValue;

    public async Task<IReadOnlyList<SecurityKey>> GetKeysAsync(bool forceRefresh, CancellationToken ct)
    {
        if (!NeedsFetch(forceRefresh)) return _keys;

        await _lock.WaitAsync(ct);
        try
        {
            if (!NeedsFetch(forceRefresh)) return _keys;
            try
            {
                var json = await httpFactory.CreateClient(HttpClientName).GetStringAsync(options.Value.CertsUri, ct);
                _keys = new JsonWebKeySet(json).GetSigningKeys().ToList();
                _fetchedAt = DateTimeOffset.UtcNow;
                logger.LogInformation("Loaded {Count} Cloudflare Access signing keys", _keys.Count);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _failedAt = DateTimeOffset.UtcNow;
                if (_keys.Count == 0) throw;
                logger.LogWarning(e, "Refreshing Cloudflare Access keys failed; keeping {Count} cached keys", _keys.Count);
            }
            return _keys;
        }
        finally
        {
            _lock.Release();
        }
    }

    private bool NeedsFetch(bool forceRefresh)
    {
        var now = DateTimeOffset.UtcNow;
        if (now - _failedAt < FailureBackoff && _keys.Count > 0) return false;
        if (_keys.Count == 0) return now - _failedAt >= FailureBackoff || _failedAt == DateTimeOffset.MinValue;
        var age = now - _fetchedAt;
        return age >= CacheFor || (forceRefresh && age > MinRefreshGap);
    }
}

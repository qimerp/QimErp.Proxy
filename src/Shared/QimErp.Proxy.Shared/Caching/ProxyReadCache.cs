using System.Text.Json;
using System.Text.Json.Serialization;

namespace QimErp.Proxy.Shared.Caching;

public sealed class ProxyReadCache(
    IDistributedCacheService cache,
    ICurrentUserService currentUser,
    IConfiguration configuration,
    IOptions<ProxyReadCacheOptions> options,
    ILogger<ProxyReadCache> logger)
    : IProxyReadCache
{
    private static readonly JsonSerializerOptions StjOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<T> GetOrCreateAsync<T>(
        string cacheKey,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(factory);

        if (!IsCacheable())
        {
            return await factory(cancellationToken);
        }

        var tenantId = currentUser.GetTenantId();
        var userId = currentUser.GetUserId();
        if (!KeyBelongsToCaller(cacheKey, tenantId, userId))
        {
            logger.LogWarning("Proxy read cache key ownership mismatch; composing without cache");
            return await factory(cancellationToken);
        }

        var ttl = TimeSpan.FromSeconds(Math.Max(1, options.Value.DefaultTtlSeconds));

        try
        {
            var cachedJson = await cache.GetAsync<string>(cacheKey);
            if (!string.IsNullOrWhiteSpace(cachedJson))
            {
                var cached = JsonSerializer.Deserialize<T>(cachedJson, StjOptions);
                if (cached is not null && !EqualityComparer<T>.Default.Equals(cached, default))
                {
                    return cached;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Proxy read cache get failed; composing without cache");
        }

        var value = await factory(cancellationToken);

        try
        {
            var payload = JsonSerializer.Serialize(value, StjOptions);
            await cache.SetAsync(cacheKey, payload, ttl);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Proxy read cache set failed; returning composed value");
        }

        return value;
    }

    private bool IsCacheable()
    {
        if (!configuration.GetValue("RedisCache:Enabled", true))
        {
            return false;
        }

        var tenantId = currentUser.GetTenantId();
        var userId = currentUser.GetUserId();
        return !string.IsNullOrWhiteSpace(tenantId) && !string.IsNullOrWhiteSpace(userId);
    }

    private static bool KeyBelongsToCaller(string cacheKey, string tenantId, string userId)
    {
        if (string.IsNullOrWhiteSpace(cacheKey)
            || string.IsNullOrWhiteSpace(tenantId)
            || string.IsNullOrWhiteSpace(userId))
        {
            return false;
        }

        return cacheKey.Contains(tenantId.Trim(), StringComparison.Ordinal)
               && cacheKey.Contains(userId.Trim(), StringComparison.Ordinal);
    }
}

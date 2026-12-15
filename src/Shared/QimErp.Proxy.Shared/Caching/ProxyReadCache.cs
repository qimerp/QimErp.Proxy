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

    public Task<T> GetOrCreateAsync<T>(
        string cacheKey,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken = default)
        => GetOrCreateAsync(
            cacheKey,
            factory,
            TimeSpan.FromSeconds(Math.Max(1, options.Value.DefaultTtlSeconds)),
            cancellationToken,
            shouldCache: null);

    public Task<T> GetOrCreateAsync<T>(
        string cacheKey,
        Func<CancellationToken, Task<T>> factory,
        Func<T, bool>? shouldCache,
        CancellationToken cancellationToken = default)
        => GetOrCreateAsync(
            cacheKey,
            factory,
            TimeSpan.FromSeconds(Math.Max(1, options.Value.DefaultTtlSeconds)),
            cancellationToken,
            shouldCache);

    public async Task<T> GetOrCreateAsync<T>(
        string cacheKey,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan ttl,
        CancellationToken cancellationToken = default,
        Func<T, bool>? shouldCache = null)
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

        var effectiveTtl = ttl > TimeSpan.Zero
            ? ttl
            : TimeSpan.FromSeconds(Math.Max(1, options.Value.DefaultTtlSeconds));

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
        if (value is null || EqualityComparer<T>.Default.Equals(value, default))
        {
            return value;
        }

        if (shouldCache is not null && !shouldCache(value))
        {
            return value;
        }

        try
        {
            var payload = JsonSerializer.Serialize(value, StjOptions);
            await cache.SetAsync(cacheKey, payload, effectiveTtl);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Proxy read cache set failed; returning composed value");
        }

        return value;
    }

    public async Task RemoveAsync(string cacheKey, CancellationToken cancellationToken = default)
    {
        if (!IsCacheable())
        {
            return;
        }

        var tenantId = currentUser.GetTenantId();
        var userId = currentUser.GetUserId();
        if (!KeyBelongsToCaller(cacheKey, tenantId, userId))
        {
            logger.LogWarning("Proxy read cache key ownership mismatch; skipping cache invalidation");
            return;
        }

        try
        {
            await cache.RemoveAsync(cacheKey);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Proxy read cache remove failed");
        }
    }

    public async Task RemoveByPatternAsync(string pattern, CancellationToken cancellationToken = default)
    {
        if (!IsCacheable())
        {
            return;
        }

        var tenantId = currentUser.GetTenantId();
        var userId = currentUser.GetUserId();
        if (!KeyBelongsToCaller(pattern, tenantId, userId))
        {
            logger.LogWarning("Proxy read cache pattern ownership mismatch; skipping cache invalidation");
            return;
        }

        try
        {
            await cache.RemoveByPatternAsync(pattern);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Proxy read cache pattern remove failed");
        }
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

        var normalizedTenant = tenantId.Trim();
        var normalizedUser = userId.Trim();
        if (normalizedTenant.Contains(':', StringComparison.Ordinal)
            || normalizedUser.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        var segment = $":{normalizedTenant}:{normalizedUser}";
        var index = cacheKey.IndexOf(segment, StringComparison.Ordinal);
        if (index < 0)
        {
            return false;
        }

        var afterIndex = index + segment.Length;
        return afterIndex == cacheKey.Length || cacheKey[afterIndex] == ':';
    }
}

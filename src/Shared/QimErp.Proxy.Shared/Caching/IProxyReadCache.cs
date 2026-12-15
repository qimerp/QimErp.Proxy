namespace QimErp.Proxy.Shared.Caching;

public interface IProxyReadCache
{
    Task<T> GetOrCreateAsync<T>(
        string cacheKey,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken = default);

    Task<T> GetOrCreateAsync<T>(
        string cacheKey,
        Func<CancellationToken, Task<T>> factory,
        Func<T, bool>? shouldCache,
        CancellationToken cancellationToken = default)
        => GetOrCreateAsync(cacheKey, factory, cancellationToken);

    Task<T> GetOrCreateAsync<T>(
        string cacheKey,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan ttl,
        CancellationToken cancellationToken = default,
        Func<T, bool>? shouldCache = null)
        => GetOrCreateAsync(cacheKey, factory, cancellationToken);

    Task RemoveAsync(string cacheKey, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    Task RemoveByPatternAsync(string pattern, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}

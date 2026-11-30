namespace QimErp.Proxy.Shared.Caching;

public interface IProxyReadCache
{
    Task<T> GetOrCreateAsync<T>(
        string cacheKey,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken = default);
}

namespace QimErp.Proxy.Ess.WebApi.Services;

public interface ICurrentEmployeeResolver
{
    Task<Guid?> ResolveAsync(CancellationToken cancellationToken = default);
}

public sealed class CurrentEmployeeResolver(
    IPeopleDownstreamClient peopleClient,
    IProxyReadCache readCache,
    ICurrentUserService currentUser)
    : ICurrentEmployeeResolver
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    private Guid? _cached;

    public async Task<Guid?> ResolveAsync(CancellationToken cancellationToken = default)
    {
        if (_cached is not null)
            return _cached;

        var tenantId = currentUser.GetTenantId();
        var userId = currentUser.GetUserId();
        var cacheKey = ProxyReadCacheKeys.CurrentEmployee(tenantId, userId);

        var resolved = await readCache.GetOrCreateAsync<Guid?>(
            cacheKey,
            async ct =>
            {
                var result = await peopleClient.GetCurrentEmployeeAsync(ct);
                if (result.IsSuccess &&
                    result.Data.TryGetProperty("id", out var idProperty) &&
                    Guid.TryParse(idProperty.GetString(), out var id))
                {
                    return id;
                }

                return null;
            },
            CacheTtl,
            cancellationToken);

        _cached = resolved;
        return resolved;
    }
}

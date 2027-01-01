using System.Text.Json;
using QimErp.Proxy.Mobile.Shared.Clients;

namespace QimErp.Proxy.Mobile.WebApi.Services;

/// <summary>Resolves the CoreHR employee GUID from /hr/employees/me (IAM tokens carry no employeeId claim), cached per request.</summary>
public interface ICurrentEmployeeResolver
{
    Task<Guid?> ResolveAsync(CancellationToken cancellationToken = default);
}

public sealed class CurrentEmployeeResolver(
    IPeopleDownstreamClient peopleClient,
    IProxyReadCache readCache,
    ICurrentUserService currentUser,
    IHttpContextAccessor httpContextAccessor)
    : ICurrentEmployeeResolver
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    private Guid? _cached;
    private string? _cachedScope;

    public async Task<Guid?> ResolveAsync(CancellationToken cancellationToken = default)
    {
        var companyScope = ProxyReadCacheKeys.ResolveCompanyScope(httpContextAccessor.HttpContext);
        if (_cached is not null && string.Equals(_cachedScope, companyScope, StringComparison.Ordinal))
            return _cached;

        var tenantId = currentUser.GetTenantId();
        var userId = currentUser.GetUserId();
        var cacheKey = ProxyReadCacheKeys.CurrentEmployee(tenantId, userId, companyScope);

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
        _cachedScope = companyScope;
        return resolved;
    }
}

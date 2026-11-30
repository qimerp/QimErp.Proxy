using Microsoft.AspNetCore.Http;

namespace QimErp.Proxy.Shared.Caching;

public static class ProxyReadCacheKeys
{
    public const string AllCompanies = "all";

    public static string EssMe(string tenantId, string userId, string companyScope)
        => $"proxy:ess:me:{tenantId}:{userId}:{NormalizeCompanyScope(companyScope)}";

    public static string EssHome(string tenantId, string userId, string companyScope)
        => $"proxy:ess:home:{tenantId}:{userId}:{NormalizeCompanyScope(companyScope)}";

    public static string NormalizeCompanyScope(string? companyScope)
        => string.IsNullOrWhiteSpace(companyScope) ? AllCompanies : companyScope.Trim();

    public static string ResolveCompanyScope(HttpContext? httpContext)
    {
        if (httpContext is null)
        {
            return AllCompanies;
        }

        if (httpContext.Request.Headers.TryGetValue("X-Company-Id", out var companyId)
            && !string.IsNullOrWhiteSpace(companyId))
        {
            return NormalizeCompanyScope(companyId.ToString());
        }

        if (httpContext.Request.Headers.TryGetValue("X-Company-Scope", out var companyScope)
            && !string.IsNullOrWhiteSpace(companyScope))
        {
            return NormalizeCompanyScope(companyScope.ToString());
        }

        return AllCompanies;
    }
}

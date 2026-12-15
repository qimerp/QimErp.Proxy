using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace QimErp.Proxy.Shared.Caching;

public static partial class ProxyReadCacheKeys
{
    public const string DefaultCompanyScope = "default";
    public const string AllCompanies = "scope:all";

    public static string CurrentEmployee(string tenantId, string userId)
        => $"proxy:current-employee:{tenantId}:{userId}";

    public static string EssMe(string tenantId, string userId, string companyScope)
        => $"proxy:ess:me:{tenantId}:{userId}:{NormalizeCompanyScope(companyScope)}";

    public static string EssHome(string tenantId, string userId, string companyScope)
        => $"proxy:ess:home:{tenantId}:{userId}:{NormalizeCompanyScope(companyScope)}";

    public static string EssFeedBootstrap(string tenantId, string userId, string companyScope)
        => $"proxy:ess:feed-bootstrap:{tenantId}:{userId}:{NormalizeCompanyScope(companyScope)}";

    public static string MobileHome(string tenantId, string userId, string companyScope)
        => $"proxy:mobile:home:{tenantId}:{userId}:{NormalizeCompanyScope(companyScope)}";

    public static string MobileBenefits(string tenantId, string userId, string companyScope)
        => $"proxy:mobile:benefits:{tenantId}:{userId}:{NormalizeCompanyScope(companyScope)}";

    public static string MobileSurveys(string tenantId, string userId, string companyScope, string variant, string payload)
        => $"proxy:mobile:surveys:{variant}:{tenantId}:{userId}:{NormalizeCompanyScope(companyScope)}:{HashPayload(payload)}";

    public static string MobileSurveysPattern(string tenantId, string userId, string companyScope)
        => $"proxy:mobile:surveys:*:{tenantId}:{userId}:{NormalizeCompanyScope(companyScope)}:*";

    public static string MobileFeed(string tenantId, string userId, string companyScope)
        => $"proxy:mobile:feed:{tenantId}:{userId}:{NormalizeCompanyScope(companyScope)}";

    public static string NormalizeCompanyScope(string? companyScope)
    {
        if (string.IsNullOrWhiteSpace(companyScope))
        {
            return DefaultCompanyScope;
        }

        var trimmed = companyScope.Trim();
        if (trimmed.Equals(DefaultCompanyScope, StringComparison.OrdinalIgnoreCase))
        {
            return DefaultCompanyScope;
        }

        if (trimmed.Equals("all", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals(AllCompanies, StringComparison.OrdinalIgnoreCase))
        {
            return AllCompanies;
        }

        if (trimmed.StartsWith("id:", StringComparison.OrdinalIgnoreCase))
        {
            var remainder = trimmed[3..];
            return Guid.TryParse(remainder, out var prefixedId)
                ? $"id:{prefixedId:D}"
                : DefaultCompanyScope;
        }

        if (Guid.TryParse(trimmed, out var parsedGuid))
        {
            return $"id:{parsedGuid:D}";
        }

        if (trimmed.StartsWith("scope:", StringComparison.OrdinalIgnoreCase))
        {
            var remainder = trimmed[6..].ToLowerInvariant();
            return SafeScopeToken().IsMatch(remainder)
                ? $"scope:{remainder}"
                : DefaultCompanyScope;
        }

        return SafeScopeToken().IsMatch(trimmed)
            ? trimmed.ToLowerInvariant()
            : DefaultCompanyScope;
    }

    public static string ResolveCompanyScope(HttpContext? httpContext)
    {
        if (httpContext is null)
        {
            return DefaultCompanyScope;
        }

        if (httpContext.Request.Headers.TryGetValue("X-Company-Id", out var companyId)
            && !string.IsNullOrWhiteSpace(companyId))
        {
            var rawId = companyId.ToString().Trim();
            return Guid.TryParse(rawId, out var parsedId)
                ? $"id:{parsedId:D}"
                : DefaultCompanyScope;
        }

        if (httpContext.Request.Headers.TryGetValue("X-Company-Scope", out var companyScope)
            && !string.IsNullOrWhiteSpace(companyScope))
        {
            var rawScope = companyScope.ToString().Trim();
            if (rawScope.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                return AllCompanies;
            }

            if (Guid.TryParse(rawScope, out var parsedScopeId))
            {
                return $"id:{parsedScopeId:D}";
            }

            var lowered = rawScope.ToLowerInvariant();
            return SafeScopeToken().IsMatch(lowered)
                ? $"scope:{lowered}"
                : DefaultCompanyScope;
        }

        return DefaultCompanyScope;
    }

    private static string HashPayload(string payload)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(bytes.AsSpan(0, 8)).ToLowerInvariant();
    }

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeScopeToken();
}

using System.Security.Claims;
using QimErp.Proxy.Shared.Clients;

namespace QimErp.Proxy.Mobile.WebApi.Services;

public sealed record MobileEffectiveContext(
    string TenantId,
    string UserId,
    string? EffectiveCompanyId,
    string CacheCompanyScope,
    bool IsAuthenticated);

public static class MobileCompanyContext
{
    private const string CompanyScopeClaim = "companyScope";
    private const string CompanyIdsClaim = "companyIds";
    private const string DefaultCompanyIdClaim = "defaultCompanyId";
    private const string CompanyIdClaim = "companyId";
    private const string ScopeAll = "all";
    private const string ScopeList = "list";

    public static Result<MobileEffectiveContext> Validate(HttpContext? httpContext, ICurrentUserService currentUser)
    {
        var tenantId = currentUser.GetTenantId()?.Trim() ?? string.Empty;
        var userId = currentUser.GetUserId()?.Trim() ?? string.Empty;
        if (httpContext?.User?.Identity?.IsAuthenticated != true)
        {
            return Result.WithSuccess(new MobileEffectiveContext(
                string.IsNullOrEmpty(tenantId) ? "default" : tenantId,
                string.IsNullOrEmpty(userId) ? "default" : userId,
                EffectiveCompanyId: null,
                CacheCompanyScope: ProxyReadCacheKeys.DefaultCompanyScope,
                IsAuthenticated: false));
        }

        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return Result.WithFailure<MobileEffectiveContext>(
                new Error("TenantContext.Missing", "Tenant context is missing for this session."),
                code: "403");
        }

        var claims = httpContext.User.Claims.ToList();
        var companyResult = ResolveEffectiveCompanyId(httpContext, claims);
        if (companyResult.IsFailure)
        {
            return Result.WithFailure<MobileEffectiveContext>(companyResult.Error!, companyResult.Message, companyResult.Code);
        }

        var effectiveCompanyId = companyResult.Data;
        var cacheScope = !string.IsNullOrWhiteSpace(effectiveCompanyId)
            ? $"id:{effectiveCompanyId}"
            : ProxyReadCacheKeys.ResolveCompanyScope(httpContext);

        return Result.WithSuccess(new MobileEffectiveContext(
            tenantId,
            string.IsNullOrWhiteSpace(userId) ? "anonymous" : userId,
            effectiveCompanyId,
            cacheScope,
            IsAuthenticated: true));
    }

    public static Result<string?> ValidateExpectedCompanyId(
        string? rawExpectedCompanyId,
        MobileEffectiveContext context,
        HttpContext? httpContext)
    {
        if (string.IsNullOrWhiteSpace(rawExpectedCompanyId))
        {
            return Result.WithSuccess<string?>(null);
        }

        if (!TryNormalizeGuid(rawExpectedCompanyId, out var normalizedExpected))
        {
            return Result.WithFailure<string?>(
                new Error("Approval.InvalidExpectedCompanyId", "expectedCompanyId must be a valid GUID."),
                code: "400");
        }

        if (context.IsAuthenticated && httpContext is not null)
        {
            var claims = httpContext.User.Claims.ToList();
            if (!IsCompanyAuthorized(claims, normalizedExpected))
            {
                return Result.WithFailure<string?>(
                    new Error("Approval.CompanyAccessDenied", "You do not have access to expectedCompanyId."),
                    code: "403");
            }
        }

        if (string.IsNullOrWhiteSpace(context.EffectiveCompanyId)
            || !string.Equals(context.EffectiveCompanyId, normalizedExpected, StringComparison.OrdinalIgnoreCase))
        {
            return Result.WithFailure<string?>(
                new Error(
                    "Approval.CompanyContextMismatch",
                    "Your active company changed after opening this approval. Reload approvals in the active company and try again."),
                code: "409");
        }

        return Result.WithSuccess<string?>(normalizedExpected);
    }

    private static Result<string?> ResolveEffectiveCompanyId(HttpContext httpContext, IReadOnlyCollection<Claim> claims)
    {
        var rawHeaderCompanyId = httpContext.Request.Headers[DownstreamCallerHeaders.CompanyIdHeader].FirstOrDefault()?.Trim();
        if (string.IsNullOrWhiteSpace(rawHeaderCompanyId))
        {
            return Result.WithSuccess<string?>(ResolveDefaultAuthorizedCompanyId(claims));
        }

        if (!TryNormalizeGuid(rawHeaderCompanyId, out var normalizedHeaderCompanyId))
        {
            return Result.WithFailure<string?>(
                new Error("CompanyContext.InvalidCompanyId", "X-Company-Id must be a valid GUID."),
                code: "400");
        }

        if (!IsCompanyAuthorized(claims, normalizedHeaderCompanyId))
        {
            return Result.WithFailure<string?>(
                new Error("CompanyContext.UnauthorizedCompany", "You do not have access to the selected company."),
                code: "403");
        }

        return Result.WithSuccess<string?>(normalizedHeaderCompanyId);
    }

    private static string? ResolveDefaultAuthorizedCompanyId(IReadOnlyCollection<Claim> claims)
    {
        var rawDefault = claims
            .FirstOrDefault(c => c.Type.Equals(DefaultCompanyIdClaim, StringComparison.OrdinalIgnoreCase))
            ?.Value
            ?? claims.FirstOrDefault(c => c.Type.Equals(CompanyIdClaim, StringComparison.OrdinalIgnoreCase))?.Value;

        if (TryNormalizeGuid(rawDefault, out var defaultGuid) && IsCompanyAuthorized(claims, defaultGuid))
        {
            return defaultGuid;
        }

        var scope = GetClaimScope(claims);
        if (string.Equals(scope, ScopeList, StringComparison.OrdinalIgnoreCase))
        {
            var allowed = ParseAllowedCompanyIds(claims);
            if (allowed.Count == 1)
            {
                return allowed.First();
            }
        }

        return null;
    }

    private static bool IsCompanyAuthorized(IReadOnlyCollection<Claim> claims, string normalizedCompanyId)
    {
        var scope = GetClaimScope(claims);
        if (string.Equals(scope, ScopeAll, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(scope, ScopeList, StringComparison.OrdinalIgnoreCase))
        {
            return ParseAllowedCompanyIds(claims).Contains(normalizedCompanyId);
        }

        return false;
    }

    private static string? GetClaimScope(IReadOnlyCollection<Claim> claims)
        => claims
            .FirstOrDefault(c => c.Type.Equals(CompanyScopeClaim, StringComparison.OrdinalIgnoreCase))
            ?.Value
            ?.Trim();

    private static HashSet<string> ParseAllowedCompanyIds(IEnumerable<Claim> claims)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var claim in claims)
        {
            if (!claim.Type.Equals(CompanyIdsClaim, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(claim.Value))
            {
                continue;
            }

            foreach (var part in claim.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (TryNormalizeGuid(part, out var normalized))
                {
                    allowed.Add(normalized);
                }
            }
        }

        return allowed;
    }

    public static bool TryNormalizeGuid(string? raw, out string normalized)
    {
        if (!string.IsNullOrWhiteSpace(raw) && Guid.TryParse(raw.Trim(), out var parsed) && parsed != Guid.Empty)
        {
            normalized = parsed.ToString("D");
            return true;
        }

        normalized = string.Empty;
        return false;
    }
}

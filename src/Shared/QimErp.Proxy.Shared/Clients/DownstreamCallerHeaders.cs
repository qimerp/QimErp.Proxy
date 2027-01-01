using System.Net.Http.Headers;
using System.Security.Claims;

namespace QimErp.Proxy.Shared.Clients;

/// <summary>Gateway JWT-forward only — never mint or attach X-Internal-Api-Key.</summary>
public static class DownstreamCallerHeaders
{
    public const string CompanyIdHeader = "X-Company-Id";
    public const string CompanyScopeHeader = "X-Company-Scope";
    public const string TenantIdHeader = "X-Tenant-Id";

    private const string CompanyScopeClaim = "companyScope";
    private const string CompanyIdsClaim = "companyIds";
    private const string DefaultCompanyIdClaim = "defaultCompanyId";
    private const string CompanyIdClaim = "companyId";
    private const string ScopeAll = "all";
    private const string ScopeList = "list";

    public static void Apply(HttpRequestMessage request, HttpContext? httpContext, bool anonymous = false)
    {
        request.Headers.Remove("Cookie");
        request.Headers.Remove(TenantIdHeader);

        if (anonymous)
        {
            request.Headers.Authorization = null;
            request.Headers.Remove(CompanyIdHeader);
            request.Headers.Remove(CompanyScopeHeader);
        }

        if (httpContext is null)
        {
            return;
        }

        if (httpContext.Request.Headers.TryGetValue("X-Correlation-Id", out var correlationId)
            && !string.IsNullOrWhiteSpace(correlationId))
        {
            request.Headers.TryAddWithoutValidation("X-Correlation-Id", correlationId.ToString());
        }

        if (httpContext.Request.Headers.TryGetValue(Http.DownstreamRetryPolicy.IdempotencyKeyHeader, out var idempotencyKey)
            && !string.IsNullOrWhiteSpace(idempotencyKey))
        {
            request.Headers.TryAddWithoutValidation(Http.DownstreamRetryPolicy.IdempotencyKeyHeader, idempotencyKey.ToString());
        }

        if (anonymous)
        {
            return;
        }

        var auth = httpContext.Request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(auth)
            && AuthenticationHeaderValue.TryParse(auth, out var parsedAuth))
        {
            request.Headers.Authorization = parsedAuth;
        }

        ResolveAuthorizedCompanyHeaders(httpContext, out var authorizedCompanyId, out var authorizedCompanyScope);

        if (!string.IsNullOrWhiteSpace(authorizedCompanyId))
        {
            request.Headers.TryAddWithoutValidation(CompanyIdHeader, authorizedCompanyId);
        }

        if (!string.IsNullOrWhiteSpace(authorizedCompanyScope))
        {
            request.Headers.TryAddWithoutValidation(CompanyScopeHeader, authorizedCompanyScope);
        }
    }

    public static void ResolveAuthorizedCompanyHeaders(
        HttpContext? httpContext,
        out string? companyId,
        out string? companyScope)
    {
        companyId = null;
        companyScope = null;

        if (httpContext?.User?.Identity?.IsAuthenticated != true)
        {
            return;
        }

        var claims = httpContext.User.Claims;
        var claimScope = claims
            .FirstOrDefault(c => c.Type.Equals(CompanyScopeClaim, StringComparison.OrdinalIgnoreCase))
            ?.Value
            ?.Trim();

        if (string.IsNullOrWhiteSpace(claimScope))
        {
            return;
        }

        var rawCompanyId = httpContext.Request.Headers[CompanyIdHeader].FirstOrDefault()?.Trim();
        var rawCompanyScope = httpContext.Request.Headers[CompanyScopeHeader].FirstOrDefault()?.Trim();

        if (claimScope.Equals(ScopeAll, StringComparison.OrdinalIgnoreCase))
        {
            if (TryNormalizeGuid(rawCompanyId, out var parsedId))
            {
                companyId = parsedId;
            }
            else if (string.IsNullOrWhiteSpace(rawCompanyId))
            {
                companyId = ResolveDefaultGuidFromClaims(claims);
            }

            if (!string.IsNullOrWhiteSpace(rawCompanyScope))
            {
                if (rawCompanyScope.Equals(ScopeAll, StringComparison.OrdinalIgnoreCase))
                {
                    companyScope = ScopeAll;
                }
                else if (TryNormalizeGuid(rawCompanyScope, out var parsedScopeId))
                {
                    companyScope = parsedScopeId;
                }
            }

            return;
        }

        if (!claimScope.Equals(ScopeList, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var allowed = ParseAllowedCompanyIds(claims);
        if (allowed.Count == 0)
        {
            return;
        }

        if (TryNormalizeGuid(rawCompanyId, out var normalizedId) && allowed.Contains(normalizedId))
        {
            companyId = normalizedId;
        }
        else if (string.IsNullOrWhiteSpace(rawCompanyId))
        {
            var fallback = ResolveDefaultGuidFromClaims(claims);
            if (fallback is not null && allowed.Contains(fallback))
            {
                companyId = fallback;
            }
            else if (allowed.Count == 1)
            {
                companyId = allowed.First();
            }
        }

        if (!string.IsNullOrWhiteSpace(rawCompanyScope))
        {
            if (rawCompanyScope.Equals(ScopeAll, StringComparison.OrdinalIgnoreCase) && allowed.Count > 1)
            {
                companyScope = ScopeAll;
            }
            else if (TryNormalizeGuid(rawCompanyScope, out var normalizedScopeId) && allowed.Contains(normalizedScopeId))
            {
                companyScope = normalizedScopeId;
            }
        }
    }

    private static HashSet<string> ParseAllowedCompanyIds(IEnumerable<Claim> claims)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal);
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

    private static string? ResolveDefaultGuidFromClaims(IEnumerable<Claim> claims)
    {
        var claimList = claims as IReadOnlyCollection<Claim> ?? claims.ToList();
        var rawDefault = claimList
            .FirstOrDefault(c => c.Type.Equals(DefaultCompanyIdClaim, StringComparison.OrdinalIgnoreCase))
            ?.Value
            ?? claimList.FirstOrDefault(c => c.Type.Equals(CompanyIdClaim, StringComparison.OrdinalIgnoreCase))?.Value;

        return TryNormalizeGuid(rawDefault, out var parsed) ? parsed : null;
    }

    private static bool TryNormalizeGuid(string? raw, out string normalized)
    {
        if (!string.IsNullOrWhiteSpace(raw) && Guid.TryParse(raw.Trim(), out var parsed))
        {
            normalized = parsed.ToString("D");
            return true;
        }

        normalized = string.Empty;
        return false;
    }
}

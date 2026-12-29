using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using QimErp.Shared.Common.Extensions;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

internal static class MobileTestAuth
{
    public const string SigningKey = "mobile-proxy-test-signing-key-not-for-production-use-0123456789";

    public static AuthenticationHeaderValue Bearer(
        string tenantId = "tenant-m",
        string userId = "user-m",
        string? companyScope = "all",
        string? companyIds = null,
        string? defaultCompanyId = null)
    {
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, userId),
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Name, "Mobile Test User"),
            new(ClaimTypes.Email, "mobile-user@example.com"),
            new("tenantId", tenantId),
        };

        if (!string.IsNullOrWhiteSpace(companyScope))
        {
            claims.Add(new Claim("companyScope", companyScope));
        }

        if (!string.IsNullOrWhiteSpace(companyIds))
        {
            claims.Add(new Claim("companyIds", companyIds));
        }

        if (!string.IsNullOrWhiteSpace(defaultCompanyId))
        {
            claims.Add(new Claim("defaultCompanyId", defaultCompanyId));
        }

        var token = TokenGenerator.GenerateToken(
            issuer: "https://qimerp.com",
            audience: "https://qimerp.com",
            claims: claims,
            signingKey: SigningKey,
            expiration: TimeSpan.FromHours(1));

        return new AuthenticationHeaderValue("Bearer", token);
    }
}

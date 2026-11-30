using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using QimErp.Shared.Common.Extensions;

namespace QimErp.Proxy.Ess.WebApi.Tests.Forward;

internal static class EssTestAuth
{
    public const string SigningKey = "ess-proxy-test-signing-key-not-for-production-use-0123456789";

    public static AuthenticationHeaderValue Bearer(
        string domainName = "umat",
        string tenantId = "tenant-a",
        string userId = "user-a")
    {
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, userId),
            new(ClaimTypes.NameIdentifier, userId),
            new(ClaimTypes.Name, "Test User"),
            new(ClaimTypes.Email, "user@example.com"),
            new("tenantId", tenantId),
            new("domainName", domainName),
        };

        var token = TokenGenerator.GenerateToken(
            issuer: "https://qimerp.com",
            audience: "https://qimerp.com",
            claims: claims,
            signingKey: SigningKey,
            expiration: TimeSpan.FromHours(1));

        return new AuthenticationHeaderValue("Bearer", token);
    }
}

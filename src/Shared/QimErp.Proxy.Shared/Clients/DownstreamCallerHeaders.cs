using System.Net.Http.Headers;

namespace QimErp.Proxy.Shared.Clients;

/// <summary>
/// DATA-02: gateway JWT-forward only — never mint or attach X-Internal-Api-Key.
/// </summary>
public static class DownstreamCallerHeaders
{
    public static void Apply(HttpRequestMessage request, HttpContext? httpContext)
    {
        if (httpContext is null)
        {
            return;
        }

        var auth = httpContext.Request.Headers.Authorization.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(auth))
        {
            request.Headers.Authorization = AuthenticationHeaderValue.Parse(auth);
        }

        if (httpContext.Request.Headers.TryGetValue("X-Correlation-Id", out var correlationId)
            && !string.IsNullOrWhiteSpace(correlationId))
        {
            request.Headers.TryAddWithoutValidation("X-Correlation-Id", correlationId.ToString());
        }

        if (httpContext.Request.Headers.TryGetValue("X-Company-Id", out var companyId)
            && !string.IsNullOrWhiteSpace(companyId))
        {
            request.Headers.TryAddWithoutValidation("X-Company-Id", companyId.ToString());
        }

        if (httpContext.Request.Headers.TryGetValue("X-Company-Scope", out var companyScope)
            && !string.IsNullOrWhiteSpace(companyScope))
        {
            request.Headers.TryAddWithoutValidation("X-Company-Scope", companyScope.ToString());
        }

        if (httpContext.Request.Headers.TryGetValue(Http.DownstreamRetryPolicy.IdempotencyKeyHeader, out var idempotencyKey)
            && !string.IsNullOrWhiteSpace(idempotencyKey))
        {
            request.Headers.TryAddWithoutValidation(Http.DownstreamRetryPolicy.IdempotencyKeyHeader, idempotencyKey.ToString());
        }
    }
}

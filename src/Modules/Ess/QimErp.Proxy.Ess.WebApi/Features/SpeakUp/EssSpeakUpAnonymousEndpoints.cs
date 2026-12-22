using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using QimErp.Proxy.Ess.WebApi.Features.Forward;
using QimErp.Proxy.Shared.Http;
using QimErp.Shared.Common.Logging;

namespace QimErp.Proxy.Ess.WebApi.Features.SpeakUp;

public static partial class EssSpeakUpAnonymousEndpoints
{
    private const long LookupBodyLimitBytes = 16 * 1024;
    private const long WriteBodyLimitBytes = 26 * 1024 * 1024;
    private static readonly HashSet<string> AllowedActions = new(StringComparer.OrdinalIgnoreCase) { "submit", "lookup", "message", "appeal" };

    public static IEndpointRouteBuilder MapEssSpeakUpAnonymousEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/ess/speakup/{action}", HandleAsync)
            .AllowAnonymous()
            .WithMetadata(AnonymousRequestMetadata.Instance)
            .WithTags("Ess.SpeakUp")
            .WithName("EssSpeakUpAnonymous")
            .WithSummary("Anonymous Speak-Up forwarder with strict header scrubbing")
            .DisableAntiforgery();
        return app;
    }

    private static async Task HandleAsync(HttpContext httpContext, IHttpClientFactory httpClientFactory, string action)
    {
        var ct = httpContext.RequestAborted;
        httpContext.Response.Headers["Cache-Control"] = "no-store";
        httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
        httpContext.Response.Headers["Referrer-Policy"] = "no-referrer";

        if (!AllowedActions.Contains(action)) { await WriteErrorAsync(httpContext, 404, "This API operation is not available.", ct); return; }

        var normalizedAction = action.ToLowerInvariant();
        if (!TryParseContentType(httpContext.Request.ContentType, allowMultipart: normalizedAction != "lookup", out var contentType)) { await WriteErrorAsync(httpContext, 415, "Unsupported request content type.", ct); return; }
        if (!TryExtractTenantDomain(httpContext.Request, out var tenantDomain)) { await WriteErrorAsync(httpContext, 400, "Invalid tenant domain header.", ct); return; }

        var limit = normalizedAction == "lookup" ? LookupBodyLimitBytes : WriteBodyLimitBytes;
        if (httpContext.Request.ContentLength is > 0 && httpContext.Request.ContentLength > limit) { await WriteErrorAsync(httpContext, 413, "The request is too large.", ct); return; }

        var isMultipart = contentType?.MediaType?.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) == true;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(isMultipart ? EssForwardConstants.MultipartTimeout : EssForwardConstants.DefaultTimeout);

        byte[]? body;
        try { body = await ReadBoundedAsync(httpContext.Request.Body, limit, timeoutCts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { await WriteErrorAsync(httpContext, 408, "The request timed out.", ct); return; }

        if (body is null) { await WriteErrorAsync(httpContext, 413, "The request is too large.", ct); return; }

        await ForwardScrubbedAsync(httpContext, httpClientFactory, normalizedAction, tenantDomain, body, contentType, timeoutCts.Token, ct);
    }

    private static async Task ForwardScrubbedAsync(
        HttpContext httpContext, IHttpClientFactory httpClientFactory, string action, string? tenantDomain,
        byte[] body, MediaTypeHeaderValue? contentType, CancellationToken timeoutToken, CancellationToken ct)
    {
        using var upstreamRequest = new HttpRequestMessage(HttpMethod.Post, $"api/governance/speakup/{action}");
        upstreamRequest.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (tenantDomain is not null) upstreamRequest.Headers.TryAddWithoutValidation("X-Tenant-Domain", tenantDomain);

        var content = new ByteArrayContent(body);
        if (contentType is not null) content.Headers.ContentType = contentType;
        upstreamRequest.Content = content;

        try
        {
            var client = httpClientFactory.CreateClient(DownstreamClientNames.Iam);
            var response = await client.SendAsync(upstreamRequest, HttpCompletionOption.ResponseHeadersRead, timeoutToken);
            var stream = await response.Content.ReadAsStreamAsync(timeoutToken);
            await using var result = new DownstreamForwardResult(response, stream);
            await ForwardResponseSanitizer.WriteAsync(httpContext, result, timeoutToken);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (!httpContext.Response.HasStarted) await WriteErrorAsync(httpContext, 504, "The service took too long to respond.", ct);
        }
        catch (HttpRequestException)
        {
            if (!httpContext.Response.HasStarted) await WriteErrorAsync(httpContext, 503, "The service is temporarily unavailable.", ct);
        }
    }

    private static bool TryParseContentType(string? raw, bool allowMultipart, out MediaTypeHeaderValue? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (!AllowedContentType().IsMatch(raw) || !MediaTypeHeaderValue.TryParse(raw, out parsed)) return false;
        return allowMultipart || string.Equals(parsed.MediaType, "application/json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryExtractTenantDomain(HttpRequest request, out string? tenantDomain)
    {
        tenantDomain = null;
        if (!request.Headers.TryGetValue("X-Tenant-Domain", out var domainValues)) return true;
        var raw = domainValues.ToString();
        if (!ValidTenantDomain().IsMatch(raw)) return false;
        tenantDomain = raw;
        return true;
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream body, long limit, CancellationToken ct)
    {
        await using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        long total = 0;
        int read;
        while ((read = await body.ReadAsync(chunk, ct)) > 0)
        {
            total += read;
            if (total > limit) return null;
            await buffer.WriteAsync(chunk.AsMemory(0, read), ct);
        }
        return buffer.ToArray();
    }

    private static Task WriteErrorAsync(HttpContext httpContext, int status, string message, CancellationToken ct)
    {
        httpContext.Response.StatusCode = status;
        return httpContext.Response.WriteAsJsonAsync(new { isSuccess = false, message }, ct);
    }

    [GeneratedRegex(@"^(application/json|multipart/form-data)(?:;[^\r\n]*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AllowedContentType();

    [GeneratedRegex(@"\A[a-zA-Z0-9.-]{1,63}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValidTenantDomain();
}

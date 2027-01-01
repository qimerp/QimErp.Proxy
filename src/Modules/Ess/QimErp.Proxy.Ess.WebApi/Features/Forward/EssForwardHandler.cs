using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using QimErp.Proxy.Shared.Http;

namespace QimErp.Proxy.Ess.WebApi.Features.Forward;

public static class EssForward
{
    public sealed record Command(
        string Service,
        string CatchAll,
        string Method,
        string QueryString,
        string? ContentType,
        Stream? Body,
        long? ContentLength) : IRequest<Outcome>;

    public abstract record Outcome;

    public sealed record Failure(int Status, string Message, string? Code = null) : Outcome;

    public sealed record Upstream(DownstreamForwardResult Result) : Outcome;

    public sealed partial class Handler(
        DownstreamRawForwarder forwarder,
        ICurrentUserService currentUser,
        IProxyReadCache readCache,
        IHttpContextAccessor httpContextAccessor,
        ILogger<Handler> logger)
        : IRequestHandler<Command, Outcome>
    {
        private static readonly HashSet<string> EssHomeInvalidatingServices = new(StringComparer.OrdinalIgnoreCase)
        {
            "workflow",
            "leave",
            "payroll",
            "performance",
            "hr",
            "employee-engagement",
        };

        private static readonly HashSet<string> ReadOnlyPostPaths = new(StringComparer.OrdinalIgnoreCase)
        {
            "/hr/feed/follows/status",
            "/hr/feed/live/ticket",
            "/workflow/preflight",
        };

        private static readonly Regex RequestContentType =
            new(@"^(application/json|multipart/form-data)(?:;[^\r\n]*)?$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        public async Task<Outcome> Handle(Command request, CancellationToken cancellationToken)
        {
            if (EssServiceRouteMap.IsReservedServiceName(request.Service)
                || !EssServiceRouteMap.TryGetClientName(request.Service, out var clientName))
            {
                return new Failure(404, "This API service is not available.");
            }

            var method = request.Method.ToUpperInvariant();
            if (!EssForwardConstants.AllowedMethods.Contains(method))
            {
                return new Failure(405, "This method is not available.");
            }

            if (request.CatchAll.Contains('%', StringComparison.Ordinal)
                || request.CatchAll.Contains('\\', StringComparison.Ordinal)
                || request.CatchAll.Contains("//", StringComparison.Ordinal))
            {
                return new Failure(400, "Invalid API path.");
            }

            var segments = request.CatchAll
                .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToArray();
            var path = EssForwardPolicy.UpstreamPath(segments);
            if (path is null)
            {
                return new Failure(400, "Invalid API path.");
            }

            if (!EssForwardPolicy.AllowsRequest(request.Service, method, path))
            {
                return new Failure(404, "This API operation is not available.");
            }

            path = EssFeedRoute.Resolve(request.Service, method, path);
            if (path is null || EssForwardPolicy.IsAnonymousRoute(path))
            {
                return new Failure(404, "This API operation is not available.");
            }

            var configDomain = EssForwardPolicy.TenantConfigDomain(request.Service, path);
            if (configDomain is not null)
            {
                var sessionDomain = currentUser.GetDomainName()?.ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(sessionDomain)
                    || !string.Equals(configDomain, sessionDomain, StringComparison.Ordinal))
                {
                    return new Failure(403, "This session belongs to another workspace.");
                }
            }

            HttpContent? content = null;
            var isMultipart = false;
            if (!method.Equals("GET", StringComparison.Ordinal))
            {
                if (!string.IsNullOrWhiteSpace(request.ContentType)
                    && !RequestContentType.IsMatch(request.ContentType))
                {
                    return new Failure(415, "Unsupported request content type.");
                }

                if (request.ContentLength is > EssForwardConstants.BodyLimitBytes)
                {
                    return new Failure(413, "The request is too large.");
                }

                if (request.Body is not null)
                {
                    var buffered = await ReadBoundedAsync(request.Body, EssForwardConstants.BodyLimitBytes, cancellationToken);
                    if (buffered is null)
                    {
                        return new Failure(413, "The request is too large.");
                    }

                    content = new ByteArrayContent(buffered);
                    if (!string.IsNullOrWhiteSpace(request.ContentType))
                    {
                        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var parsedContentType))
                        {
                            content.Dispose();
                            return new Failure(415, "Unsupported request content type.");
                        }

                        content.Headers.ContentType = parsedContentType;
                        isMultipart = parsedContentType.MediaType?.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) == true;
                    }
                }
            }

            var relativeUrl = $"api{path}{request.QueryString}";
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(isMultipart
                ? EssForwardConstants.MultipartTimeout
                : EssForwardConstants.DefaultTimeout);

            try
            {
                var result = await forwarder.ForwardAsync(
                    clientName,
                    new HttpMethod(method),
                    relativeUrl,
                    content,
                    timeoutCts.Token);

                if (!method.Equals("GET", StringComparison.Ordinal)
                    && !IsReadOnlyPost(method, path)
                    && result.StatusCode is >= 200 and < 300)
                {
                    await TryInvalidateReadCacheAsync(request.Service, method, path, cancellationToken);
                }

                return new Upstream(result);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Ess forward upstream timeout for {Service} {Method}", request.Service, method);
                return new Failure(504, "The service took too long to respond.");
            }
            catch (HttpRequestException ex)
            {
                logger.LogWarning(ex, "Ess forward upstream unavailable for {Service} {Method}", request.Service, method);
                return new Failure(503, "The service is temporarily unavailable.");
            }
            finally
            {
                content?.Dispose();
            }
        }

        private async Task TryInvalidateReadCacheAsync(
            string service,
            string method,
            string upstreamPath,
            CancellationToken cancellationToken)
        {
            var isHomeService = EssHomeInvalidatingServices.Contains(service);
            var isHrService = service.Equals("hr", StringComparison.OrdinalIgnoreCase);
            var isFeedWrite = isHrService
                && (upstreamPath.Equals("/hr/feed", StringComparison.OrdinalIgnoreCase)
                    || upstreamPath.StartsWith("/hr/feed/", StringComparison.OrdinalIgnoreCase));
            var isProfileOrHrWrite = (isHrService && !isFeedWrite)
                || (service.Equals("iam", StringComparison.OrdinalIgnoreCase)
                    && upstreamPath.StartsWith("/auth/users/me/", StringComparison.OrdinalIgnoreCase));

            if (!isHomeService && !isProfileOrHrWrite)
            {
                return;
            }

            var tenantId = currentUser.GetTenantId();
            var userId = currentUser.GetUserId();
            if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(userId))
            {
                return;
            }

            var companyScope = ProxyReadCacheKeys.ResolveCompanyScope(httpContextAccessor.HttpContext);
            string[] scopes = companyScope.StartsWith("id:", StringComparison.OrdinalIgnoreCase)
                ? [companyScope, ProxyReadCacheKeys.DefaultCompanyScope, ProxyReadCacheKeys.AllCompanies]
                : [companyScope];

            foreach (var scope in scopes)
            {
                if (isHomeService)
                {
                    await BestEffortRemoveAsync(
                        ProxyReadCacheKeys.EssHome(tenantId, userId, scope),
                        service,
                        method,
                        cancellationToken);
                }

                if (isProfileOrHrWrite)
                {
                    await BestEffortRemoveAsync(
                        ProxyReadCacheKeys.EssMe(tenantId, userId, scope),
                        service,
                        method,
                        cancellationToken);
                }

                if (isFeedWrite)
                {
                    await BestEffortRemoveAsync(
                        ProxyReadCacheKeys.EssFeedBootstrap(tenantId, userId, scope),
                        service,
                        method,
                        cancellationToken);
                }
            }
        }

        private static bool IsReadOnlyPost(string method, string upstreamPath)
            => method.Equals("POST", StringComparison.Ordinal)
                && (upstreamPath.EndsWith("/page", StringComparison.OrdinalIgnoreCase)
                    || ReadOnlyPostPaths.Contains(upstreamPath));

        private async Task BestEffortRemoveAsync(
            string cacheKey,
            string service,
            string method,
            CancellationToken cancellationToken)
        {
            try
            {
                await readCache.RemoveAsync(cacheKey, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Ess forward read-cache invalidation failed for {Service} {Method}",
                    service,
                    method);
            }
        }

        private static async Task<byte[]?> ReadBoundedAsync(Stream body, long limit, CancellationToken cancellationToken)
        {
            await using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            long total = 0;
            while (true)
            {
                var read = await body.ReadAsync(chunk.AsMemory(0, chunk.Length), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > limit)
                {
                    return null;
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
            }

            return buffer.ToArray();
        }
    }
}

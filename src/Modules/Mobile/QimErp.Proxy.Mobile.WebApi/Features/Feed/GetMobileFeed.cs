using System.Text.Json;

namespace QimErp.Proxy.Mobile.WebApi.Features.Feed;

public static class GetMobileFeed
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

    public class Query : IRequest<Result<JsonElement>> { }

    public class Handler(
        IPeopleDownstreamClient peopleClient,
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Query, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Query request, CancellationToken cancellationToken)
        {
            var scope = MobileCompanyContext.Validate(httpContextAccessor.HttpContext, currentUser);
            if (scope.IsFailure)
                return Result.WithFailure<JsonElement>(scope.Error!, scope.Message, scope.Code);

            var context = scope.Data!;
            var cacheKey = ProxyReadCacheKeys.MobileFeed(context.TenantId, context.UserId, context.CacheCompanyScope);

            Result<JsonElement>? failure = null;
            var cached = await readCache.GetOrCreateAsync<JsonElement?>(
                cacheKey,
                async ct =>
                {
                    var result = await peopleClient.GetFeedAsync(ct);
                    if (result.IsFailure)
                    {
                        failure = result;
                        return null;
                    }

                    if (result.Data.ValueKind == JsonValueKind.Object &&
                        result.Data.TryGetProperty("items", out var items) &&
                        items.ValueKind == JsonValueKind.Array)
                    {
                        // The manager web feed also supports non-employee administrators. ESS is employee-only.
                        if (!result.Data.TryGetProperty("viewerEmployeeId", out var viewer) ||
                            viewer.ValueKind != JsonValueKind.String ||
                            !viewer.TryGetGuid(out var employeeId) || employeeId == Guid.Empty)
                        {
                            failure = Result.WithFailure<JsonElement>(
                                new Error("GetMobileFeed.EmployeeRequired", "Employee access is required."),
                                code: "403");
                            return null;
                        }

                        return items.Clone();
                    }

                    failure = Result.WithFailure<JsonElement>(
                        new Error("GetMobileFeed.InvalidPage", "Invalid company feed response."),
                        code: "502");
                    return null;
                },
                CacheTtl,
                cancellationToken);

            return cached is { } data
                ? Result.WithSuccess(data)
                : failure ?? Result.WithFailure<JsonElement>(
                      new Error("GetMobileFeed.Unavailable", "Downstream service is unavailable."),
                      code: "503");
        }
    }
}

public class GetMobileFeedEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.Feed,
                [Authorize] async (HttpContext context, ISender sender, CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(context.Response);
                    return (await sender.Send(new GetMobileFeed.Query(), cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Me)
            .WithName("MobileFeed")
            .WithSummary("Mobile ESS company feed for the current employee");
    }
}

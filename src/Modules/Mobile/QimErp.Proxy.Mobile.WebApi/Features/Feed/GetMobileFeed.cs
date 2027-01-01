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
            var companyScope = ProxyReadCacheKeys.ResolveCompanyScope(httpContextAccessor.HttpContext);
            var cacheKey = ProxyReadCacheKeys.MobileFeed(
                currentUser.GetTenantId(),
                currentUser.GetUserId(),
                companyScope);

            Result<JsonElement>? failure = null;
            var cached = await readCache.GetOrCreateAsync<JsonElement?>(
                cacheKey,
                async ct =>
                {
                    var result = await peopleClient.GetFeedAsync(ct);
                    if (result.IsSuccess)
                    {
                        return result.Data.Clone();
                    }

                    failure = result;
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
                [Authorize] async (ISender sender, CancellationToken cancellationToken) =>
                    (await sender.Send(new GetMobileFeed.Query(), cancellationToken)).ToIResult())
            .WithTags(MobileApiConstants.Tags.Me)
            .WithName("MobileFeed")
            .WithSummary("Mobile ESS company news feed for the current employee");
    }
}

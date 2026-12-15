using System.Text.Json;

namespace QimErp.Proxy.Mobile.WebApi.Features.Benefits;

public static class GetMobileBenefits
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

    public class Query : IRequest<Result<JsonElement>> { }

    public class Handler(
        IBenefitDownstreamClient benefitClient,
        ICurrentEmployeeResolver currentEmployeeResolver,
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Query, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Query request, CancellationToken cancellationToken)
        {
            var companyScope = ProxyReadCacheKeys.ResolveCompanyScope(httpContextAccessor.HttpContext);
            var cacheKey = ProxyReadCacheKeys.MobileBenefits(
                currentUser.GetTenantId(),
                currentUser.GetUserId(),
                companyScope);

            Result<JsonElement>? failure = null;
            var cached = await readCache.GetOrCreateAsync<JsonElement?>(
                cacheKey,
                async ct =>
                {
                    var employeeId = await currentEmployeeResolver.ResolveAsync(ct);
                    if (employeeId is null)
                    {
                        failure = Result.WithFailure<JsonElement>(
                            new Error("GetMobileBenefits.NoEmployee", "Employee id could not be resolved."),
                            code: "400");
                        return null;
                    }

                    var result = await benefitClient.GetEmployeeEnrollmentsAsync(employeeId.Value, activeOnly: true, ct);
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
                      new Error("GetMobileBenefits.Unavailable", "Downstream service is unavailable."),
                      code: "503");
        }
    }
}

public class GetMobileBenefitsEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.Benefits,
                [Authorize] async (ISender sender, CancellationToken cancellationToken) =>
                    (await sender.Send(new GetMobileBenefits.Query(), cancellationToken)).ToIResult())
            .WithTags(MobileApiConstants.Tags.Benefits)
            .WithName("MobileBenefits")
            .WithSummary("Mobile ESS my benefit enrollments");
    }
}

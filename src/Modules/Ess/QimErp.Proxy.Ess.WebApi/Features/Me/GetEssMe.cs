using Microsoft.AspNetCore.Http;

namespace QimErp.Proxy.Ess.WebApi.Features.Me;

public static class GetEssMe
{
    public class Query : IRequest<Result<EssMeResponse>> { }

    public class Handler(
        IIamDownstreamClient iamClient,
        IPeopleDownstreamClient peopleClient,
        ICurrentEmployeeResolver currentEmployeeResolver,
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Query, Result<EssMeResponse>>
    {
        public async Task<Result<EssMeResponse>> Handle(Query request, CancellationToken cancellationToken)
        {
            var companyScope = ProxyReadCacheKeys.ResolveCompanyScope(httpContextAccessor.HttpContext);
            var cacheKey = ProxyReadCacheKeys.EssMe(
                currentUser.GetTenantId(),
                currentUser.GetUserId(),
                companyScope);
            var response = await readCache.GetOrCreateAsync(
                cacheKey,
                ct => ComposeAsync(ct),
                cancellationToken);
            return Result.WithSuccess(response);
        }

        private async Task<EssMeResponse> ComposeAsync(CancellationToken cancellationToken)
        {
            var degraded = new List<string>();
            JsonElement? user = null;
            JsonElement? employee = null;

            var meResult = await iamClient.GetMeAsync(cancellationToken);
            if (meResult.IsSuccess)
            {
                user = meResult.Data;
            }
            else
            {
                degraded.Add("user");
            }

            var employeeId = await currentEmployeeResolver.ResolveAsync(cancellationToken);
            if (employeeId is { } resolvedEmployeeId)
            {
                var employeeResult = await peopleClient.GetEmployeeAsync(resolvedEmployeeId, cancellationToken);
                if (employeeResult.IsSuccess)
                {
                    employee = employeeResult.Data;
                }
                else
                {
                    degraded.Add("employee");
                }
            }
            else
            {
                degraded.Add("employee");
            }

            return new EssMeResponse
            {
                User = user,
                Employee = employee,
                DegradedSections = degraded
            };
        }
    }
}

public class GetEssMeEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(EssApiConstants.Url.Me,
                [Authorize] async (ISender sender, CancellationToken cancellationToken) =>
                    (await sender.Send(new GetEssMe.Query(), cancellationToken)).ToIResult())
            .WithTags(EssApiConstants.Tags.Me)
            .WithName("EssMe")
            .WithSummary("ESS current user + employee");
    }
}

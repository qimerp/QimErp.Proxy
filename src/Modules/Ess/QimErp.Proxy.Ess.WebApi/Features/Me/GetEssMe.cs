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
                ComposeAsync,
                shouldCache: static r => r.DegradedSections.Count == 0,
                cancellationToken);
            return Result.WithSuccess(response);
        }

        private static readonly TimeSpan SectionTimeout = TimeSpan.FromSeconds(8);

        private async Task<EssMeResponse> ComposeAsync(CancellationToken cancellationToken)
        {
            var userTask = LoadUserAsync(cancellationToken);
            var employeeTask = LoadEmployeeAsync(cancellationToken);
            await Task.WhenAll(userTask, employeeTask);

            var user = await userTask;
            var employee = await employeeTask;
            var degraded = new List<string>();
            if (user is null)
                degraded.Add("user");
            if (employee is null)
                degraded.Add("employee");

            return new EssMeResponse
            {
                User = user,
                Employee = employee,
                DegradedSections = degraded
            };
        }

        private async Task<JsonElement?> LoadUserAsync(CancellationToken cancellationToken)
        {
            using var sectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            sectionCts.CancelAfter(SectionTimeout);
            try
            {
                var userResult = await iamClient.GetMeAsync(sectionCts.Token).WaitAsync(sectionCts.Token);
                return userResult.IsSuccess ? userResult.Data : null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (HttpRequestException)
            {
                return null;
            }
        }

        private async Task<JsonElement?> LoadEmployeeAsync(CancellationToken cancellationToken)
        {
            using var sectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            sectionCts.CancelAfter(SectionTimeout);
            try
            {
                var employeeId = await currentEmployeeResolver.ResolveAsync(sectionCts.Token)
                    .WaitAsync(sectionCts.Token);
                if (employeeId is not { } id)
                    return null;
                var result = await peopleClient.GetEmployeeAsync(id, sectionCts.Token)
                    .WaitAsync(sectionCts.Token);
                return result.IsSuccess ? result.Data : null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (HttpRequestException)
            {
                return null;
            }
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

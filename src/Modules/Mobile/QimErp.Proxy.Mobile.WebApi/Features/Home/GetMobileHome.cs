using System.Text.Json;

namespace QimErp.Proxy.Mobile.WebApi.Features.Home;

public static class GetMobileHome
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

    public sealed class Query : IRequest<Result<MobileHomeResponse>>
    {
        public bool SummaryOnly { get; init; }
    }

    internal static string SummaryKey(string key) => "summary:" + key;

    internal static Task InvalidateAsync(IProxyReadCache cache, string key, CancellationToken ct)
        => Task.WhenAll(cache.RemoveAsync(key, ct), cache.RemoveAsync(SummaryKey(key), ct));

    public class Handler(
        IPerformanceDownstreamClient performanceClient,
        ILeaveDownstreamClient leaveClient,
        IWorkflowDownstreamClient workflowClient,
        IPayrollDownstreamClient payrollClient,
        ICurrentEmployeeResolver currentEmployeeResolver,
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Query, Result<MobileHomeResponse>>
    {
        public async Task<Result<MobileHomeResponse>> Handle(Query request, CancellationToken cancellationToken)
        {
            var companyScope = ProxyReadCacheKeys.ResolveCompanyScope(httpContextAccessor.HttpContext);
            var cacheKey = ProxyReadCacheKeys.MobileHome(
                currentUser.GetTenantId(),
                currentUser.GetUserId(),
                companyScope);

            var response = await readCache.GetOrCreateAsync(
                request.SummaryOnly ? SummaryKey(cacheKey) : cacheKey,
                ct => ComposeAsync(request.SummaryOnly, ct),
                CacheTtl,
                cancellationToken,
                shouldCache: static r => r.DegradedSections.Count == 0);
            return Result.WithSuccess(response);
        }

        private static readonly TimeSpan SectionTimeout = TimeSpan.FromSeconds(8);

        private async Task<MobileHomeResponse> ComposeAsync(bool summaryOnly, CancellationToken cancellationToken)
        {
            var essHomeTask = summaryOnly
                ? Task.FromResult<(string Section, JsonElement? Data, bool Failed)>(("essHome", null, false))
                : ResolveEssHomeAsync(cancellationToken);
            var leaveTask = TrySectionAsync(
                ct => leaveClient.GetBalanceAsync(ct), "leaveBalance", cancellationToken);
            var workflowTask = TrySectionAsync(
                ct => workflowClient.GetPendingAsync(1, 5, ct), "pendingApprovals", cancellationToken);
            var payrollTask = TrySectionAsync(
                ct => payrollClient.GetMySummaryAsync(ct), "payrollSummary", cancellationToken);

            var sections = await Task.WhenAll(essHomeTask, leaveTask, workflowTask, payrollTask);

            var degraded = sections.Where(s => s.Failed).Select(s => s.Section).ToList();
            var bySection = sections.ToDictionary(s => s.Section, s => s.Data);

            return new MobileHomeResponse
            {
                EssHome = bySection.GetValueOrDefault("essHome"),
                LeaveBalance = bySection.GetValueOrDefault("leaveBalance"),
                PendingApprovals = bySection.GetValueOrDefault("pendingApprovals"),
                PayrollSummary = bySection.GetValueOrDefault("payrollSummary"),
                DegradedSections = degraded
            };
        }

        private async Task<(string Section, JsonElement? Data, bool Failed)> ResolveEssHomeAsync(
            CancellationToken cancellationToken)
        {
            Guid? employeeId;
            using var resolveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            resolveCts.CancelAfter(SectionTimeout);
            try
            {
                employeeId = await currentEmployeeResolver.ResolveAsync(resolveCts.Token)
                    .WaitAsync(resolveCts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return ("essHome", null, true);
            }
            catch (TimeoutException)
            {
                return ("essHome", null, true);
            }
            catch (HttpRequestException)
            {
                return ("essHome", null, true);
            }

            if (employeeId is not { } resolvedEmployeeId)
            {
                return ("essHome", null, true);
            }

            return await TrySectionAsync(
                ct => performanceClient.GetEssHomeAsync(resolvedEmployeeId, ct),
                "essHome",
                cancellationToken);
        }

        private static async Task<(string Section, JsonElement? Data, bool Failed)> TrySectionAsync(
            Func<CancellationToken, Task<Result<JsonElement>>> action,
            string section,
            CancellationToken cancellationToken)
        {
            using var sectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            sectionCts.CancelAfter(SectionTimeout);
            try
            {
                var result = await action(sectionCts.Token).WaitAsync(sectionCts.Token);
                if (result is { IsSuccess: true })
                {
                    return (section, result.Data, false);
                }

                return (section, null, true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return (section, null, true);
            }
            catch (TimeoutException)
            {
                return (section, null, true);
            }
            catch (HttpRequestException)
            {
                return (section, null, true);
            }
        }
    }
}

public class GetMobileHomeEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.Home,
                [Authorize] async (bool? summaryOnly, HttpContext context, ICurrentUserService user,
                    ISender sender, CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(context.Response);
                    var scope = MobileCompanyContext.Validate(context, user);
                    if (scope.IsFailure) return scope.ToMobileIResult();
                    if (scope.Data?.IsAuthenticated != true || string.IsNullOrWhiteSpace(user.GetUserId()))
                        return Results.Forbid();
                    return (await sender.Send(new GetMobileHome.Query { SummaryOnly = summaryOnly == true },
                        cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Home)
            .WithName("MobileHome")
            .WithSummary("Mobile ESS home composition");
    }
}

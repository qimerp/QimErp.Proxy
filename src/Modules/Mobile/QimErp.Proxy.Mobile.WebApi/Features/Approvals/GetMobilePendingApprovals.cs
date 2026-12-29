namespace QimErp.Proxy.Mobile.WebApi.Features.Approvals;

public static class GetMobilePendingApprovals
{
    public class Query : IRequest<Result<JsonElement>>
    {
        public int Page { get; set; } = 1;
        public int PageSize { get; set; } = 20;
        public string? Module { get; set; }
        public string? EntityType { get; set; }
        public string? Priority { get; set; }
        public string? Search { get; set; }
        public string? View { get; set; }
        public string? Sort { get; set; }
        public bool? SortDescending { get; set; }
        public bool? OverdueOnly { get; set; }
    }

    public class Handler(
        IWorkflowDownstreamClient workflowClient,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Query, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Query request, CancellationToken cancellationToken)
        {
            var contextResult = MobileCompanyContext.Validate(httpContextAccessor.HttpContext, currentUser);
            if (contextResult.IsFailure)
            {
                return Task.FromResult(Result.WithFailure<JsonElement>(
                    contextResult.Error!, contextResult.Message, contextResult.Code));
            }

            if (HasNoExtraFilters(request))
            {
                return workflowClient.GetPendingAsync(request.Page, request.PageSize, cancellationToken);
            }

            return workflowClient.GetPendingAsync(BuildQueryString(request), cancellationToken);
        }

        private static bool HasNoExtraFilters(Query request)
            => string.IsNullOrWhiteSpace(request.Module)
               && string.IsNullOrWhiteSpace(request.EntityType)
               && string.IsNullOrWhiteSpace(request.Priority)
               && string.IsNullOrWhiteSpace(request.Search)
               && string.IsNullOrWhiteSpace(request.View)
               && string.IsNullOrWhiteSpace(request.Sort)
               && request.SortDescending is null
               && request.OverdueOnly is null;

        private static string BuildQueryString(Query request)
        {
            var parts = new List<string>
            {
                $"page={Math.Max(1, request.Page)}",
                $"pageSize={Math.Clamp(request.PageSize, 1, 100)}"
            };
            AppendIfPresent(parts, "module", request.Module);
            AppendIfPresent(parts, "entityType", request.EntityType);
            AppendIfPresent(parts, "priority", request.Priority);
            AppendIfPresent(parts, "search", request.Search);
            AppendIfPresent(parts, "view", request.View);
            AppendIfPresent(parts, "sort", request.Sort);
            if (request.SortDescending is { } sortDesc)
            {
                parts.Add($"sortDescending={(sortDesc ? "true" : "false")}");
            }

            if (request.OverdueOnly is { } overdueOnly)
            {
                parts.Add($"overdueOnly={(overdueOnly ? "true" : "false")}");
            }

            return "?" + string.Join("&", parts);
        }

        private static void AppendIfPresent(List<string> parts, string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                parts.Add($"{key}={Uri.EscapeDataString(value.Trim())}");
            }
        }
    }
}

public class GetMobilePendingApprovalsEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.ApprovalsPending,
                [Authorize] async (
                    HttpContext httpContext,
                    [AsParameters] GetMobilePendingApprovals.Query query,
                    ISender sender,
                    CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(httpContext.Response);
                    return (await sender.Send(query, cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Approvals)
            .WithName("MobilePendingApprovals");
    }
}

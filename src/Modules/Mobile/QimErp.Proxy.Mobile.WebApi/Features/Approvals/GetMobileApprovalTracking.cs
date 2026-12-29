using QimErp.Proxy.Mobile.WebApi.Features.Notifications;

namespace QimErp.Proxy.Mobile.WebApi.Features.Approvals;

public static class GetMobileApprovalHistory
{
    public sealed record Query(string EntityType, string EntityId, int Page = 1, int PageSize = 20)
        : IRequest<Result<JsonElement>>;

    public sealed class Handler(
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

            if (string.IsNullOrWhiteSpace(request.EntityType) || string.IsNullOrWhiteSpace(request.EntityId))
            {
                return Task.FromResult(Result.WithFailure<JsonElement>(
                    new Error("Approval.InvalidHistoryFilter", "entityType and entityId are required."),
                    code: "400"));
            }

            var page = Math.Max(1, request.Page);
            var pageSize = Math.Clamp(request.PageSize, 1, 100);
            return workflowClient.GetHistoryAsync(request.EntityType.Trim(), request.EntityId.Trim(), page, pageSize, cancellationToken);
        }
    }
}

public static class GetMobileMySubmissions
{
    public sealed record Command(JsonElement Body) : IRequest<Result<JsonElement>>;

    public sealed class Handler(
        IWorkflowDownstreamClient workflowClient,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            var contextResult = MobileCompanyContext.Validate(httpContextAccessor.HttpContext, currentUser);
            if (contextResult.IsFailure)
            {
                return Task.FromResult(Result.WithFailure<JsonElement>(
                    contextResult.Error!, contextResult.Message, contextResult.Code));
            }

            object body = request.Body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? new { pageNumber = 1, pageSize = 20 }
                : JsonSerializer.Deserialize<object>(request.Body.GetRawText())!;
            return workflowClient.GetMySubmissionsAsync(body, cancellationToken);
        }
    }
}

public class GetMobileApprovalTrackingEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.ApprovalsHistory,
                [Authorize] async (
                    HttpContext httpContext,
                    string entityType,
                    string entityId,
                    int? page,
                    int? pageSize,
                    ISender sender,
                    CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(httpContext.Response);
                    var query = new GetMobileApprovalHistory.Query(entityType, entityId, page ?? 1, pageSize ?? 20);
                    return (await sender.Send(query, cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Approvals)
            .WithName("MobileApprovalHistory")
            .WithSummary("Workflow history for an entity");

        app.MapPost(MobileApiConstants.Url.ApprovalsMySubmissions,
                [Authorize] async (HttpContext httpContext, ISender sender, CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(httpContext.Response);
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpContext.Request, cancellationToken);
                    if (!ok)
                    {
                        return error!;
                    }

                    return (await sender.Send(new GetMobileMySubmissions.Command(body), cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Approvals)
            .WithName("MobileMySubmissions")
            .WithSummary("Track requests submitted by the current employee");
    }
}

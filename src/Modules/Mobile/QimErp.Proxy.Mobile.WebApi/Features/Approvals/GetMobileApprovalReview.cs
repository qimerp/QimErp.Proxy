namespace QimErp.Proxy.Mobile.WebApi.Features.Approvals;

public static class GetMobileApprovalReview
{
    public sealed record Query(string ApprovalRequestId) : IRequest<Result<JsonElement>>;

    public sealed class Handler(
        IWorkflowDownstreamClient workflowClient,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Query, Result<JsonElement>>
    {
        public async Task<Result<JsonElement>> Handle(Query request, CancellationToken cancellationToken)
        {
            var contextResult = MobileCompanyContext.Validate(httpContextAccessor.HttpContext, currentUser);
            if (contextResult.IsFailure)
            {
                return Result.WithFailure<JsonElement>(
                    contextResult.Error!, contextResult.Message, contextResult.Code);
            }

            if (string.IsNullOrWhiteSpace(request.ApprovalRequestId)
                || !Guid.TryParse(request.ApprovalRequestId.Trim(), out var approvalRequestId)
                || approvalRequestId == Guid.Empty)
            {
                return Result.WithFailure<JsonElement>(
                    new Error(
                        "Approval.InvalidApprovalRequestId",
                        "approvalRequestId must be a valid canonical GUID, not a Temporal workflow string."),
                    code: "400");
            }

            var result = await workflowClient.GetReviewAsync(approvalRequestId, cancellationToken);
            if (result.IsFailure || result.Data.ValueKind != JsonValueKind.Object) return result;
            var projection = result.Data.Deserialize<Dictionary<string, JsonElement>>()!;
            projection["supportsReassignmentLookup"] = JsonSerializer.SerializeToElement(
                MobileReassignment.SupportsLookup(result.Data, approvalRequestId, httpContextAccessor.HttpContext,
                    currentUser, contextResult.Data!));
            return Result.WithSuccess(JsonSerializer.SerializeToElement(projection));
        }
    }
}

public class GetMobileApprovalReviewEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.ApprovalsReview,
                [Authorize] async (
                    HttpContext httpContext,
                    string approvalRequestId,
                    ISender sender,
                    CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(httpContext.Response);
                    return (await sender.Send(new GetMobileApprovalReview.Query(approvalRequestId), cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Approvals)
            .WithName("MobileApprovalReview")
            .WithSummary("Get read-only approval review detail by canonical approvalRequestId");

        app.MapGet(MobileApiConstants.Url.ApprovalsReviewById,
                [Authorize] async (
                    HttpContext httpContext,
                    string approvalRequestId,
                    ISender sender,
                    CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(httpContext.Response);
                    return (await sender.Send(new GetMobileApprovalReview.Query(approvalRequestId), cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Approvals)
            .WithName("MobileApprovalReviewById")
            .WithSummary("Get read-only approval review detail by canonical approvalRequestId");
    }
}

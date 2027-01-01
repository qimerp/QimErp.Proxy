using QimErp.Proxy.Mobile.WebApi.Features.Notifications;

namespace QimErp.Proxy.Mobile.WebApi.Features.Approvals;

public static class ApproveMobileApproval
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public JsonElement Body { get; set; }
    }

    public class Handler(
        IWorkflowDownstreamClient workflowClient,
        MobileApprovalDecisionExecutor executor)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
            => executor.ExecuteAsync(
                request.Body,
                action: "approve",
                reasonPropertyName: "comments",
                requireReason: false,
                downstreamCall: workflowClient.ApproveAsync,
                cancellationToken: cancellationToken);
    }
}

public class ApproveMobileApprovalEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.ApprovalsApprove,
                [Authorize] async (HttpContext httpContext, ISender sender, CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(httpContext.Response);
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpContext.Request, cancellationToken);
                    if (!ok)
                    {
                        return error!;
                    }

                    var command = new ApproveMobileApproval.Command { Body = body };
                    return (await sender.Send(command, cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Approvals)
            .WithName("MobileApprove")
            .WithSummary("Approve an open workflow step (canonical IDs, expectedCompanyId & Idempotency-Key required)");
    }
}

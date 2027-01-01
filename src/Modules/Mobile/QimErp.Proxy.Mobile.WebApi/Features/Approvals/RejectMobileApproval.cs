using QimErp.Proxy.Mobile.WebApi.Features.Notifications;

namespace QimErp.Proxy.Mobile.WebApi.Features.Approvals;

public static class RejectMobileApproval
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
                action: "reject",
                reasonPropertyName: "rejectionReason",
                requireReason: true,
                downstreamCall: workflowClient.RejectAsync,
                cancellationToken: cancellationToken);
    }
}

public class RejectMobileApprovalEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.ApprovalsReject,
                [Authorize] async (HttpContext httpContext, ISender sender, CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(httpContext.Response);
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpContext.Request, cancellationToken);
                    if (!ok)
                    {
                        return error!;
                    }

                    var command = new RejectMobileApproval.Command { Body = body };
                    return (await sender.Send(command, cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Approvals)
            .WithName("MobileReject")
            .WithSummary("Reject an open workflow step (canonical IDs, rejectionReason, expectedCompanyId & Idempotency-Key required)");
    }
}

using QimErp.Proxy.Mobile.WebApi.Features.Notifications;

namespace QimErp.Proxy.Mobile.WebApi.Features.Approvals;

public static class ReturnMobileApproval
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
                action: "return",
                reasonPropertyName: "returnComment",
                requireReason: true,
                downstreamCall: workflowClient.ReturnAsync,
                cancellationToken: cancellationToken);
    }
}

public class ReturnMobileApprovalEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.ApprovalsReturn,
                [Authorize] async (HttpContext httpContext, ISender sender, CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(httpContext.Response);
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpContext.Request, cancellationToken);
                    if (!ok)
                    {
                        return error!;
                    }

                    var command = new ReturnMobileApproval.Command { Body = body };
                    return (await sender.Send(command, cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Approvals)
            .WithName("MobileReturn")
            .WithSummary("Return an open workflow step for correction (canonical IDs, returnComment, expectedCompanyId & Idempotency-Key required)");
    }
}

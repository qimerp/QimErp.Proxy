namespace QimErp.Proxy.Mobile.WebApi.Features.Approvals;

public static class GetMobileApprovalStatus
{
    public sealed record Query(string WorkflowId, string? ApprovalRequestId = null)
        : IRequest<Result<MobileApprovalStatusResponse>>;

    public sealed class Handler(
        IWorkflowDownstreamClient workflowClient,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Query, Result<MobileApprovalStatusResponse>>
    {
        public async Task<Result<MobileApprovalStatusResponse>> Handle(Query request, CancellationToken cancellationToken)
        {
            var contextResult = MobileCompanyContext.Validate(httpContextAccessor.HttpContext, currentUser);
            if (contextResult.IsFailure)
            {
                return Result.WithFailure<MobileApprovalStatusResponse>(
                    contextResult.Error!, contextResult.Message, contextResult.Code);
            }

            if (string.IsNullOrWhiteSpace(request.WorkflowId)
                || !Guid.TryParse(request.WorkflowId.Trim(), out var workflowGuid)
                || workflowGuid == Guid.Empty)
            {
                return Result.WithFailure<MobileApprovalStatusResponse>(
                    new Error("Approval.InvalidWorkflowId", "workflowId must be a valid canonical workflow record GUID."),
                    code: "400");
            }

            Guid? approvalRequestGuid = null;
            if (!string.IsNullOrWhiteSpace(request.ApprovalRequestId))
            {
                if (!Guid.TryParse(request.ApprovalRequestId.Trim(), out var parsedApproval) || parsedApproval == Guid.Empty)
                {
                    return Result.WithFailure<MobileApprovalStatusResponse>(
                        new Error("Approval.InvalidApprovalRequestId", "approvalRequestId must be a valid canonical GUID."),
                        code: "400");
                }

                approvalRequestGuid = parsedApproval;
            }

            var detailResult = await workflowClient.GetWorkflowByIdAsync(workflowGuid, cancellationToken);
            if (detailResult.IsFailure)
            {
                return Result.WithFailure<MobileApprovalStatusResponse>(
                    detailResult.Error!, detailResult.Message, detailResult.Code);
            }

            return await BuildResolutionAsync(
                workflowGuid,
                approvalRequestGuid,
                detailResult.Data,
                contextResult.Data!,
                cancellationToken);
        }

        private async Task<Result<MobileApprovalStatusResponse>> BuildResolutionAsync(
            Guid workflowGuid,
            Guid? approvalRequestGuid,
            JsonElement data,
            MobileEffectiveContext context,
            CancellationToken cancellationToken)
        {
            var status = ReadStatus(data);
            var isTerminal = IsTerminalStatus(status);
            var actions = TryGetElement(data, "actions");
            var (isPendingForCaller, resolution) = await ResolveCallerStateAsync(
                isTerminal, status, approvalRequestGuid, actions, cancellationToken);

            var isSettled = isTerminal || resolution == "step_closed";
            return Result.WithSuccess(new MobileApprovalStatusResponse(
                WorkflowRecordId: workflowGuid,
                ApprovalRequestId: approvalRequestGuid,
                WorkflowId: ReadString(data, "workflowId"),
                Status: status,
                CurrentState: ReadString(data, "currentState"),
                IsSettled: isSettled,
                IsPendingForCaller: isPendingForCaller,
                Resolution: resolution,
                CompanyId: context.EffectiveCompanyId,
                CompletedAt: ReadDateTime(data, "completedAt"),
                CompletedByName: ReadString(data, "completedByName"),
                RejectionReason: ReadString(data, "rejectionReason"),
                Actions: actions,
                Steps: TryGetElement(data, "steps")));
        }

        private async Task<(bool IsPending, string Resolution)> ResolveCallerStateAsync(
            bool isTerminal,
            string status,
            Guid? approvalRequestGuid,
            JsonElement? actions,
            CancellationToken cancellationToken)
        {
            if (isTerminal)
            {
                return (false, ResolveTerminalLabel(status));
            }

            if (approvalRequestGuid is { } stepId)
            {
                var reviewResult = await workflowClient.GetReviewAsync(stepId, cancellationToken);
                if (reviewResult.IsSuccess)
                {
                    return (true, "pending");
                }

                if (reviewResult.Code == "404" || reviewResult.Error?.Code == "WorkflowReview.NotFound")
                {
                    return (false, "not_found");
                }

                if (reviewResult.Code == "409" || reviewResult.Error?.Code == "WorkflowReview.Closed")
                {
                    return (false, "step_closed");
                }

                if (reviewResult.Code == "403")
                {
                    return (false, "not_permitted");
                }

                return (false, "in_progress");
            }

            if (actions is { ValueKind: JsonValueKind.Object } actionObj)
            {
                var canAct = IsTrue(actionObj, "canApprove")
                    || IsTrue(actionObj, "canReject")
                    || IsTrue(actionObj, "canReturn");
                return canAct ? (true, "pending") : (false, "not_permitted");
            }

            return (false, "in_progress");
        }

        private static bool IsTrue(JsonElement obj, string key)
            => obj.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.True;

        private static string ReadStatus(JsonElement data)
        {
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("status", out var prop))
            {
                return "Unknown";
            }

            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var num))
            {
                return num switch
                {
                    0 => "NotStarted",
                    1 => "InProgress",
                    2 => "Approved",
                    3 => "Rejected",
                    4 => "OnHold",
                    5 => "Cancelled",
                    6 => "Returned",
                    7 => "TimedOut",
                    _ => num.ToString()
                };
            }

            return prop.ToString();
        }

        private static bool IsTerminalStatus(string status)
            => status.Equals("Approved", StringComparison.OrdinalIgnoreCase)
               || status.Equals("Rejected", StringComparison.OrdinalIgnoreCase)
               || status.Equals("Cancelled", StringComparison.OrdinalIgnoreCase)
               || status.Equals("Returned", StringComparison.OrdinalIgnoreCase)
               || status.Equals("TimedOut", StringComparison.OrdinalIgnoreCase);

        private static string ResolveTerminalLabel(string status)
            => status.ToLowerInvariant() switch
            {
                "approved" => "already_completed",
                "rejected" or "cancelled" or "returned" or "timedout" => "already_terminated",
                _ => "pending"
            };

        private static string? ReadString(JsonElement data, string key)
            => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var prop) && prop.ValueKind != JsonValueKind.Null
                ? prop.ToString()
                : null;

        private static DateTime? ReadDateTime(JsonElement data, string key)
            => data.ValueKind == JsonValueKind.Object
               && data.TryGetProperty(key, out var prop)
               && prop.ValueKind == JsonValueKind.String
               && prop.TryGetDateTime(out var dt)
                ? dt
                : null;

        private static JsonElement? TryGetElement(JsonElement data, string key)
            => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var prop) && prop.ValueKind != JsonValueKind.Null
                ? prop.Clone()
                : null;
    }
}

public class GetMobileApprovalStatusEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.ApprovalsStatus,
                [Authorize] async (
                    HttpContext httpContext,
                    string workflowId,
                    string? approvalRequestId,
                    ISender sender,
                    CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(httpContext.Response);
                    var query = new GetMobileApprovalStatus.Query(workflowId, approvalRequestId);
                    return (await sender.Send(query, cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Approvals)
            .WithName("MobileApprovalStatus")
            .WithSummary("Deterministic approval status and retry ambiguity resolution lookup");
    }
}

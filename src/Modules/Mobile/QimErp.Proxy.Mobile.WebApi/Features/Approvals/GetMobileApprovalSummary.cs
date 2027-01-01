using System.Text.Json.Nodes;
using QimErp.Proxy.Mobile.WebApi.Features.Capabilities;

namespace QimErp.Proxy.Mobile.WebApi.Features.Approvals;

public static class GetMobileApprovalSummary
{
    public sealed record Query(string? Module = null, string? EntityType = null) : IRequest<Result<JsonElement>>;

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

            var downstream = await workflowClient.GetPendingSummaryAsync(
                request.Module,
                request.EntityType,
                cancellationToken);
            if (downstream.IsFailure)
            {
                return downstream;
            }

            var enriched = EnrichWithCapabilities(downstream.Data, contextResult.Data!);
            return Result.WithSuccess(enriched, downstream.Message ?? "Request Sent Successfully", downstream.Code ?? "200");
        }

        private static JsonElement EnrichWithCapabilities(JsonElement summaryData, MobileEffectiveContext context)
        {
            var node = summaryData.ValueKind == JsonValueKind.Object
                ? JsonNode.Parse(summaryData.GetRawText())?.AsObject() ?? new JsonObject()
                : new JsonObject();

            node["channel"] = "mobile";
            node["companyId"] = context.EffectiveCompanyId;

            var capObj = new JsonObject();
            foreach (var (key, status) in MobileCapabilityCatalog.BuildApprovalSummary())
            {
                capObj[key] = status;
            }

            node["capabilities"] = capObj;
            using var doc = JsonDocument.Parse(node.ToJsonString());
            return doc.RootElement.Clone();
        }
    }
}

public class GetMobileApprovalSummaryEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.ApprovalsSummary,
                [Authorize] async (
                    HttpContext httpContext,
                    string? module,
                    string? entityType,
                    ISender sender,
                    CancellationToken cancellationToken) =>
                {
                    MobileResponseHeaders.ApplyNoStore(httpContext.Response);
                    var query = new GetMobileApprovalSummary.Query(module, entityType);
                    return (await sender.Send(query, cancellationToken)).ToMobileIResult();
                })
            .WithTags(MobileApiConstants.Tags.Approvals)
            .WithName("MobileApprovalsSummary")
            .WithSummary("Pending approval counts and mobile approval capability summary");
    }
}

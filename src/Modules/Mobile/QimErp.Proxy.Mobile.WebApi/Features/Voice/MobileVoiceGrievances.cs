using System.Text.Json.Nodes;
using QimErp.Proxy.Mobile.WebApi.Features.Notifications;

namespace QimErp.Proxy.Mobile.WebApi.Features.Voice;

public static class GetMobileVoiceGrievances
{
    public class Query : IRequest<Result<JsonElement>>
    {
        public int PageNumber { get; set; } = 1;
        public int PageSize { get; set; } = 25;
        public string? SearchTerm { get; set; }
    }

    public class Handler(IEmployeeEngagementDownstreamClient engagementClient)
        : IRequestHandler<Query, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Query request, CancellationToken cancellationToken)
        {
            var body = new
            {
                pageNumber = Math.Max(1, request.PageNumber),
                pageSize = Math.Clamp(request.PageSize, 1, 100),
                searchTerm = string.IsNullOrWhiteSpace(request.SearchTerm) ? null : request.SearchTerm.Trim()
            };
            return engagementClient.GetMyGrievancesPageAsync(body, cancellationToken);
        }
    }
}

public static class RaiseMobileVoiceGrievance
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public JsonElement Body { get; set; }
    }

    public class Handler(IEmployeeEngagementDownstreamClient engagementClient)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            object body = request.Body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? new { }
                : JsonSerializer.Deserialize<object>(request.Body.GetRawText())!;
            return engagementClient.RaiseMyGrievanceAsync(body, cancellationToken);
        }
    }
}

public static class GetMobileVoiceGrievanceDetail
{
    public class Query : IRequest<Result<JsonElement>>
    {
        public Guid Id { get; set; }
    }

    public class Handler(IEmployeeEngagementDownstreamClient engagementClient)
        : IRequestHandler<Query, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Query request, CancellationToken cancellationToken)
            => engagementClient.GetGrievanceAsync(request.Id, cancellationToken);
    }
}

public static class PostMobileVoiceGrievanceMessage
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public Guid Id { get; set; }
        public JsonElement Body { get; set; }
    }

    public class Handler(IEmployeeEngagementDownstreamClient engagementClient)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            var payload = new JsonObject();
            if (request.Body.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in request.Body.EnumerateObject())
                {
                    if (property.Name.Equals("isInternal", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    payload[property.Name] = JsonNode.Parse(property.Value.GetRawText());
                }
            }

            payload["isInternal"] = false;
            return engagementClient.PostGrievanceMessageAsync(request.Id, payload, cancellationToken);
        }
    }
}

public class MobileVoiceGrievancesEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.VoiceGrievances,
                [Authorize] async (
                    int? pageNumber,
                    int? pageSize,
                    string? searchTerm,
                    ISender sender,
                    CancellationToken cancellationToken) =>
                {
                    var query = new GetMobileVoiceGrievances.Query
                    {
                        PageNumber = pageNumber ?? 1,
                        PageSize = pageSize ?? 25,
                        SearchTerm = searchTerm
                    };
                    return (await sender.Send(query, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.Voice)
            .WithName("MobileVoiceGrievancesList")
            .WithSummary("Mobile ESS list own grievance cases");

        app.MapPost(MobileApiConstants.Url.VoiceGrievances,
                [Authorize] async (HttpRequest httpRequest, ISender sender, CancellationToken cancellationToken) =>
                {
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);
                    if (!ok) return error!;
                    var command = new RaiseMobileVoiceGrievance.Command { Body = body };
                    return (await sender.Send(command, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.Voice)
            .WithName("MobileVoiceGrievanceCreate")
            .WithSummary("Mobile ESS raise a self-service grievance case");

        app.MapGet(MobileApiConstants.Url.VoiceGrievanceDetail,
                [Authorize] async (Guid id, ISender sender, CancellationToken cancellationToken) =>
                    (await sender.Send(new GetMobileVoiceGrievanceDetail.Query { Id = id }, cancellationToken)).ToIResult())
            .WithTags(MobileApiConstants.Tags.Voice)
            .WithName("MobileVoiceGrievanceDetail")
            .WithSummary("Mobile ESS read own grievance case detail");

        app.MapPost(MobileApiConstants.Url.VoiceGrievanceMessages,
                [Authorize] async (Guid id, HttpRequest httpRequest, ISender sender, CancellationToken cancellationToken) =>
                {
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);
                    if (!ok) return error!;
                    var command = new PostMobileVoiceGrievanceMessage.Command
                    {
                        Id = id,
                        Body = body
                    };
                    return (await sender.Send(command, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.Voice)
            .WithName("MobileVoiceGrievanceMessageCreate")
            .WithSummary("Mobile ESS reply to own grievance case");
    }
}

using System.Text.Json;

namespace QimErp.Proxy.Mobile.WebApi.Features.Notifications;

public static class GetMobileNotifications
{
    private static readonly JsonElement EmptyObject = ParseEmptyObject();

    public class Command : IRequest<Result<JsonElement>>
    {
        public JsonElement Body { get; set; }
    }

    public class Handler(INotificationsDownstreamClient notificationsClient) : IRequestHandler<Command, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            object body = request.Body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? new { pageNumber = 1, pageSize = 50 }
                : JsonSerializer.Deserialize<object>(request.Body.GetRawText())!;
            return notificationsClient.GetInboxPageAsync(body, cancellationToken);
        }
    }

    public static async Task<JsonElement> ReadBodyOrEmptyObjectAsync(
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
    {
        if (httpRequest.ContentLength == 0)
        {
            return EmptyObject;
        }

        using var reader = new StreamReader(httpRequest.Body, leaveOpen: true);
        var raw = await reader.ReadToEndAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return EmptyObject;
        }

        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    private static JsonElement ParseEmptyObject()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }
}

public class GetMobileNotificationsEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapPost(MobileApiConstants.Url.NotificationsPage,
                [Authorize] async (HttpRequest httpRequest, ISender sender, CancellationToken cancellationToken) =>
                {
                    var body = await GetMobileNotifications.ReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);
                    var command = new GetMobileNotifications.Command { Body = body };
                    return (await sender.Send(command, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.Notifications)
            .WithName("MobileNotificationsPage")
            .WithSummary("Mobile ESS notification inbox");
    }
}

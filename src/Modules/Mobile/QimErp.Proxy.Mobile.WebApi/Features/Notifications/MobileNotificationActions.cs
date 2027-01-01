using System.Text.Json;

namespace QimErp.Proxy.Mobile.WebApi.Features.Notifications;

public static class GetMobileNotificationsUnreadCount
{
    public class Query : IRequest<Result<JsonElement>> { }

    public class Handler(INotificationsDownstreamClient notificationsClient)
        : IRequestHandler<Query, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Query request, CancellationToken cancellationToken)
            => notificationsClient.GetUnreadCountAsync(cancellationToken);
    }
}

public static class MarkMobileNotificationRead
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public Guid Id { get; set; }
    }

    public class Handler(INotificationsDownstreamClient notificationsClient)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
            => notificationsClient.MarkReadAsync(request.Id, cancellationToken);
    }
}

public static class MarkAllMobileNotificationsRead
{
    public class Command : IRequest<Result<JsonElement>>
    {
        public JsonElement Body { get; set; }
    }

    public class Handler(INotificationsDownstreamClient notificationsClient)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
        {
            object? body = request.Body.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
                ? null
                : JsonSerializer.Deserialize<object>(request.Body.GetRawText());
            return notificationsClient.MarkAllReadAsync(body, cancellationToken);
        }
    }
}

public static class CreateMobileNotificationsLiveTicket
{
    public class Command : IRequest<Result<JsonElement>> { }

    public class Handler(INotificationsDownstreamClient notificationsClient)
        : IRequestHandler<Command, Result<JsonElement>>
    {
        public Task<Result<JsonElement>> Handle(Command request, CancellationToken cancellationToken)
            => notificationsClient.CreateLiveTicketAsync(cancellationToken);
    }
}

public class MobileNotificationActionsEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(MobileApiConstants.Url.NotificationsUnreadCount,
                [Authorize] async (ISender sender, CancellationToken cancellationToken) =>
                    (await sender.Send(new GetMobileNotificationsUnreadCount.Query(), cancellationToken)).ToIResult())
            .WithTags(MobileApiConstants.Tags.Notifications)
            .WithName("MobileNotificationsUnreadCount")
            .WithSummary("Mobile ESS notification unread count");

        app.MapPost(MobileApiConstants.Url.NotificationMarkRead,
                [Authorize] async (Guid id, ISender sender, CancellationToken cancellationToken) =>
                    (await sender.Send(new MarkMobileNotificationRead.Command { Id = id }, cancellationToken)).ToIResult())
            .WithTags(MobileApiConstants.Tags.Notifications)
            .WithName("MobileNotificationMarkRead")
            .WithSummary("Mobile ESS mark notification as read");

        app.MapPost(MobileApiConstants.Url.NotificationsReadAll,
                [Authorize] async (HttpRequest httpRequest, ISender sender, CancellationToken cancellationToken) =>
                {
                    var (ok, body, error) = await GetMobileNotifications.TryReadBodyOrEmptyObjectAsync(httpRequest, cancellationToken);
                    if (!ok)
                    {
                        return error!;
                    }

                    var command = new MarkAllMobileNotificationsRead.Command { Body = body };
                    return (await sender.Send(command, cancellationToken)).ToIResult();
                })
            .WithTags(MobileApiConstants.Tags.Notifications)
            .WithName("MobileNotificationsReadAll")
            .WithSummary("Mobile ESS mark all notifications as read");

        app.MapPost(MobileApiConstants.Url.NotificationsLiveTicket,
                [Authorize] async (ISender sender, CancellationToken cancellationToken) =>
                    (await sender.Send(new CreateMobileNotificationsLiveTicket.Command(), cancellationToken)).ToIResult())
            .WithTags(MobileApiConstants.Tags.Notifications)
            .WithName("MobileNotificationsLiveTicket")
            .WithSummary("Mobile ESS notification live stream ticket");
    }
}

namespace QimErp.Proxy.Mobile.Shared.Clients;

public interface INotificationsDownstreamClient
{
    Task<Result<JsonElement>> GetInboxPageAsync(object body, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetUnreadCountAsync(CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> MarkReadAsync(Guid id, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> MarkAllReadAsync(object? body = null, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> CreateLiveTicketAsync(CancellationToken cancellationToken = default);
}

public sealed class NotificationsDownstreamClient(
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    ILogger<NotificationsDownstreamClient> logger)
    : DownstreamHttpClientBase(httpClientFactory, httpContextAccessor, logger), INotificationsDownstreamClient
{
    protected override string ClientName => DownstreamClientNames.Notifications;

    public Task<Result<JsonElement>> GetInboxPageAsync(object body, CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.NotificationsInboxPage, body, cancellationToken);

    public Task<Result<JsonElement>> GetUnreadCountAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(MobileApiConstants.Downstream.NotificationsInboxUnreadCount, cancellationToken);

    public Task<Result<JsonElement>> MarkReadAsync(Guid id, CancellationToken cancellationToken = default)
        => PostRawAsync(string.Format(MobileApiConstants.Downstream.NotificationsInboxMarkRead, id), null, cancellationToken);

    public Task<Result<JsonElement>> MarkAllReadAsync(object? body = null, CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.NotificationsInboxReadAll, body, cancellationToken);

    public Task<Result<JsonElement>> CreateLiveTicketAsync(CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.NotificationsLiveTicket, null, cancellationToken);
}

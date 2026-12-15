namespace QimErp.Proxy.Mobile.Shared.Clients;

public interface IEmployeeEngagementDownstreamClient
{
    Task<Result<JsonElement>> GetMyGrievancesPageAsync(object body, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> RaiseMyGrievanceAsync(object body, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetGrievanceAsync(Guid id, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> PostGrievanceMessageAsync(Guid id, object body, CancellationToken cancellationToken = default);
}

public sealed class EmployeeEngagementDownstreamClient(
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    ILogger<EmployeeEngagementDownstreamClient> logger)
    : DownstreamHttpClientBase(httpClientFactory, httpContextAccessor, logger), IEmployeeEngagementDownstreamClient
{
    protected override string ClientName => DownstreamClientNames.EmployeeEngagement;

    public Task<Result<JsonElement>> GetMyGrievancesPageAsync(object body, CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.GrievanceMyPage, body, cancellationToken);

    public Task<Result<JsonElement>> RaiseMyGrievanceAsync(object body, CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.GrievanceRaiseMy, body, cancellationToken);

    public Task<Result<JsonElement>> GetGrievanceAsync(Guid id, CancellationToken cancellationToken = default)
        => GetRawAsync(string.Format(MobileApiConstants.Downstream.GrievanceDetail, id), cancellationToken);

    public Task<Result<JsonElement>> PostGrievanceMessageAsync(Guid id, object body, CancellationToken cancellationToken = default)
        => PostRawAsync(string.Format(MobileApiConstants.Downstream.GrievanceMessages, id), body, cancellationToken);
}

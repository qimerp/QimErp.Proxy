namespace QimErp.Proxy.Mobile.Shared.Clients;

public interface IEmployeeEngagementDownstreamClient
{
    Task<Result<JsonElement>> SendHrMessageAsync(string subject, string body, CancellationToken ct);
    Task<Result<JsonElement>> RecognitionTypesAsync(CancellationToken ct);
    Task<Result<JsonElement>> RecognitionTypeAsync(Guid id, CancellationToken ct);
    Task<Result<JsonElement>> CreateRecognitionAsync(object body, CancellationToken ct);
    Task<Result<JsonElement>> GrievanceCategoriesAsync(CancellationToken ct);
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

    public Task<Result<JsonElement>> SendHrMessageAsync(string subject, string body, CancellationToken ct)
        => PostRawAsync("api/hr/engagement/messages", new { subject, body, channels = "inApp" }, ct);

    private const string RecognitionTypes = "api/hr/engagement/lookups/recognition-types";

    public Task<Result<JsonElement>> RecognitionTypesAsync(CancellationToken ct)
        => GetRawAsync(RecognitionTypes + "?PageNumber=1&PageSize=50&IsActive=true", ct);

    public Task<Result<JsonElement>> RecognitionTypeAsync(Guid id, CancellationToken ct)
        => GetRawAsync($"{RecognitionTypes}/{id:D}", ct);

    public Task<Result<JsonElement>> CreateRecognitionAsync(object body, CancellationToken ct)
        => PostRawAsync("api/hr/engagement/recognitions", body, ct);

    public Task<Result<JsonElement>> GrievanceCategoriesAsync(CancellationToken ct)
        => GetRawAsync("api/hr/engagement/lookups/grievance-categories?pageNumber=1&pageSize=100&isActive=true", ct);

    public Task<Result<JsonElement>> GetMyGrievancesPageAsync(object body, CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.GrievanceMyPage, body, cancellationToken);

    public Task<Result<JsonElement>> RaiseMyGrievanceAsync(object body, CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.GrievanceRaiseMy, body, cancellationToken);

    public Task<Result<JsonElement>> GetGrievanceAsync(Guid id, CancellationToken cancellationToken = default)
        => GetRawAsync(string.Format(MobileApiConstants.Downstream.GrievanceDetail, id), cancellationToken);

    public Task<Result<JsonElement>> PostGrievanceMessageAsync(Guid id, object body, CancellationToken cancellationToken = default)
        => PostRawAsync(string.Format(MobileApiConstants.Downstream.GrievanceMessages, id), body, cancellationToken);
}

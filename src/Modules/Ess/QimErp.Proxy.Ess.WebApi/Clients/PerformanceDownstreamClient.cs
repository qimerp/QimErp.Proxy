namespace QimErp.Proxy.Ess.WebApi.Clients;

public interface IPerformanceDownstreamClient
{
    Task<Result<JsonElement>> GetEssHomeAsync(Guid employeeId, CancellationToken cancellationToken = default);
}

public sealed class PerformanceDownstreamClient(
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    ILogger<PerformanceDownstreamClient> logger)
    : DownstreamHttpClientBase(httpClientFactory, httpContextAccessor, logger), IPerformanceDownstreamClient
{
    protected override string ClientName => DownstreamClientNames.Performance;

    public Task<Result<JsonElement>> GetEssHomeAsync(Guid employeeId, CancellationToken cancellationToken = default)
        => GetRawAsync(string.Format(EssApiConstants.Downstream.PerformanceEssHome, employeeId), cancellationToken);
}

namespace QimErp.Proxy.Ess.WebApi.Clients;

public interface ILeaveDownstreamClient
{
    Task<Result<JsonElement>> GetBalanceAsync(CancellationToken cancellationToken = default);
}

public sealed class LeaveDownstreamClient(
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    ILogger<LeaveDownstreamClient> logger)
    : DownstreamHttpClientBase(httpClientFactory, httpContextAccessor, logger), ILeaveDownstreamClient
{
    protected override string ClientName => DownstreamClientNames.Leave;

    public Task<Result<JsonElement>> GetBalanceAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(EssApiConstants.Downstream.LeaveBalance, cancellationToken);
}

namespace QimErp.Proxy.Ess.WebApi.Clients;

public interface IPeopleDownstreamClient
{
    Task<Result<JsonElement>> GetCurrentEmployeeAsync(CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetEmployeeAsync(Guid employeeId, CancellationToken cancellationToken = default);
}

public sealed class PeopleDownstreamClient(
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    ILogger<PeopleDownstreamClient> logger)
    : DownstreamHttpClientBase(httpClientFactory, httpContextAccessor, logger), IPeopleDownstreamClient
{
    protected override string ClientName => DownstreamClientNames.People;

    public Task<Result<JsonElement>> GetCurrentEmployeeAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(EssApiConstants.Downstream.PeopleCurrentEmployee, cancellationToken);

    public Task<Result<JsonElement>> GetEmployeeAsync(Guid employeeId, CancellationToken cancellationToken = default)
        => GetRawAsync(string.Format(EssApiConstants.Downstream.PeopleEmployee, employeeId), cancellationToken);
}

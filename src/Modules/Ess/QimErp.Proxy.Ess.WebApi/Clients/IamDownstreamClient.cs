namespace QimErp.Proxy.Ess.WebApi.Clients;

public interface IIamDownstreamClient
{
    Task<Result<JsonElement>> GetMeAsync(CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetPermissionsAsync(CancellationToken cancellationToken = default);
}

public sealed class IamDownstreamClient(
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    ILogger<IamDownstreamClient> logger)
    : DownstreamHttpClientBase(httpClientFactory, httpContextAccessor, logger), IIamDownstreamClient
{
    protected override string ClientName => DownstreamClientNames.Iam;

    public Task<Result<JsonElement>> GetMeAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(EssApiConstants.Downstream.IamMe, cancellationToken);

    public Task<Result<JsonElement>> GetPermissionsAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(EssApiConstants.Downstream.IamPermissions, cancellationToken);
}

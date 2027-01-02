namespace QimErp.Proxy.Mobile.Shared.Clients;

public interface ILearningDownstreamClient
{
    Task<Result<JsonElement>> GetAsync(string relativePath, CancellationToken ct);
    Task<Result<JsonElement>> PostAsync(string relativePath, object payload, CancellationToken ct);
}

public sealed class LearningDownstreamClient(
    IHttpClientFactory factory, IHttpContextAccessor accessor, ILogger<LearningDownstreamClient> logger)
    : DownstreamHttpClientBase(factory, accessor, logger), ILearningDownstreamClient
{
    protected override string ClientName => DownstreamClientNames.Learning;

    public Task<Result<JsonElement>> GetAsync(string relativePath, CancellationToken ct)
        => GetRawAsync(relativePath, ct);

    public Task<Result<JsonElement>> PostAsync(string relativePath, object payload, CancellationToken ct)
        => PostRawAsync(relativePath, payload, ct);
}

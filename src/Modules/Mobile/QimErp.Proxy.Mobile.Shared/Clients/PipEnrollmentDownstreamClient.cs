namespace QimErp.Proxy.Mobile.Shared.Clients;

public sealed class PipEnrollmentDownstreamClient(
    IHttpClientFactory factory, IHttpContextAccessor accessor, ILogger<PipEnrollmentDownstreamClient> logger)
    : DownstreamHttpClientBase(factory, accessor, logger)
{
    protected override string ClientName => DownstreamClientNames.Performance;
    private const string Path = "api/hr/performance/pip/enrollments";

    public Task<Result<JsonElement>> MineAsync(CancellationToken ct) => GetRawAsync(Path + "?scope=mine", ct);

    public Task<Result<JsonElement>> DetailAsync(Guid id, CancellationToken ct) => GetRawAsync($"{Path}/{id:D}", ct);
}

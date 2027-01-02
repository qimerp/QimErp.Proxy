namespace QimErp.Proxy.Mobile.Shared.Clients;

public sealed class AssignedFeedbackDownstreamClient(
    IHttpClientFactory factory, IHttpContextAccessor accessor, ILogger<AssignedFeedbackDownstreamClient> logger)
    : DownstreamHttpClientBase(factory, accessor, logger)
{
    protected override string ClientName => DownstreamClientNames.Performance;
    private const string Base = "api/hr/performance/";

    public Task<Result<JsonElement>> PageAsync(string collection, Guid self, int pageNumber, CancellationToken ct)
    {
        object payload = collection == "feedback-360" ? new { pageNumber, pageSize = 50, providerEmployeeId = self }
            : new { pageNumber, pageSize = 50 };
        return PostRawAsync(Base + collection + "/page", payload, ct);
    }

    public Task<Result<JsonElement>> ReadAsync(Guid id, CancellationToken ct) =>
        GetRawAsync(Base + $"feedback-360/{id:D}", ct);

    public Task<Result<JsonElement>> RespondAsync(Guid id, object payload, CancellationToken ct) =>
        PostRawAsync(Base + $"feedback-360/{id:D}/competency-ratings/batch", payload, ct);
}

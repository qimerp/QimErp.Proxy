namespace QimErp.Proxy.Ess.WebApi.Clients;

public interface IWorkflowDownstreamClient
{
    Task<Result<JsonElement>> GetPendingAsync(int page, int pageSize, CancellationToken cancellationToken = default);
}

public sealed class WorkflowDownstreamClient(
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    ILogger<WorkflowDownstreamClient> logger)
    : DownstreamHttpClientBase(httpClientFactory, httpContextAccessor, logger), IWorkflowDownstreamClient
{
    protected override string ClientName => DownstreamClientNames.Workflow;

    public Task<Result<JsonElement>> GetPendingAsync(int page, int pageSize, CancellationToken cancellationToken = default)
        => GetRawAsync($"{EssApiConstants.Downstream.WorkflowPending}?page={page}&pageSize={pageSize}", cancellationToken);
}

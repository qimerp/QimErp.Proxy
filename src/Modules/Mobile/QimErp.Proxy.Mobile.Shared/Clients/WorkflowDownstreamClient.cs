namespace QimErp.Proxy.Mobile.Shared.Clients;

public interface IWorkflowDownstreamClient
{
    Task<Result<JsonElement>> GetMyDelegationsAsync(CancellationToken ct);
    Task<Result<JsonElement>> GetPendingAsync(int page, int pageSize, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetPendingAsync(string queryString, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetPendingSummaryAsync(string? module, string? entityType, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetReviewAsync(Guid approvalRequestId, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> ApproveAsync(object body, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> ApproveAsync(object body, IReadOnlyDictionary<string, string>? extraHeaders, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> RejectAsync(object body, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> RejectAsync(object body, IReadOnlyDictionary<string, string>? extraHeaders, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> ReturnAsync(object body, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> ReturnAsync(object body, IReadOnlyDictionary<string, string>? extraHeaders, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetWorkflowByIdAsync(Guid workflowId, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetHistoryAsync(string entityType, string entityId, int page, int pageSize, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetMySubmissionsAsync(object body, CancellationToken cancellationToken = default);
}

public sealed class WorkflowDownstreamClient(
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    ILogger<WorkflowDownstreamClient> logger)
    : DownstreamHttpClientBase(httpClientFactory, httpContextAccessor, logger), IWorkflowDownstreamClient
{
    protected override string ClientName => DownstreamClientNames.Workflow;

    public async Task<Result<JsonElement>> GetMyDelegationsAsync(CancellationToken ct)
    {
        // Platform returns {data:[...]} without isSuccess. Keep the shared capped JWT-forwarding
        // transport and handle this one envelope locally, without relaxing the standard parser.
        var response = await GetFileAsync("api/workflow/delegations", ct);
        if (response.IsFailure)
            return Failed(response.Code);
        if (response.Data is not { Content: var bytes } || bytes.LongLength > MaxJsonResponseBytes)
            return Failed("502");
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                (root.TryGetProperty("isFailure", out var failure) && failure.ValueKind != JsonValueKind.False) ||
                (root.TryGetProperty("isSuccess", out var success) && success.ValueKind != JsonValueKind.True) ||
                (root.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null) ||
                !root.TryGetProperty("data", out var rows) || rows.ValueKind != JsonValueKind.Array)
                return Failed("502");
            return Result.WithSuccess(rows.Clone());
        }
        catch (JsonException)
        {
            return Failed("502");
        }

        static Result<JsonElement> Failed(string? code) => Result.WithFailure<JsonElement>(
            new Error("Delegations.Unavailable", "Unable to read delegations."), code: code ?? "502");
    }

    public Task<Result<JsonElement>> GetPendingAsync(int page, int pageSize, CancellationToken cancellationToken = default)
        => GetPendingAsync($"?page={page}&pageSize={pageSize}", cancellationToken);

    public Task<Result<JsonElement>> GetPendingAsync(string queryString, CancellationToken cancellationToken = default)
        => GetRawAsync($"{MobileApiConstants.Downstream.WorkflowPending}{queryString}", cancellationToken);

    public Task<Result<JsonElement>> GetPendingSummaryAsync(
        string? module,
        string? entityType,
        CancellationToken cancellationToken = default)
    {
        var query = BuildSummaryQuery(module, entityType);
        return GetRawAsync($"{MobileApiConstants.Downstream.WorkflowPendingSummary}{query}", cancellationToken);
    }

    public Task<Result<JsonElement>> GetReviewAsync(Guid approvalRequestId, CancellationToken cancellationToken = default)
        => GetRawAsync(string.Format(MobileApiConstants.Downstream.WorkflowReview, approvalRequestId.ToString("D")), cancellationToken);

    public Task<Result<JsonElement>> ApproveAsync(object body, CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.WorkflowApprove, body, cancellationToken);

    public Task<Result<JsonElement>> ApproveAsync(
        object body,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.WorkflowApprove, body, extraHeaders, cancellationToken);

    public Task<Result<JsonElement>> RejectAsync(object body, CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.WorkflowReject, body, cancellationToken);

    public Task<Result<JsonElement>> RejectAsync(
        object body,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.WorkflowReject, body, extraHeaders, cancellationToken);

    public Task<Result<JsonElement>> ReturnAsync(object body, CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.WorkflowReturn, body, cancellationToken);

    public Task<Result<JsonElement>> ReturnAsync(
        object body,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.WorkflowReturn, body, extraHeaders, cancellationToken);

    public Task<Result<JsonElement>> GetWorkflowByIdAsync(Guid workflowId, CancellationToken cancellationToken = default)
        => GetRawAsync(string.Format(MobileApiConstants.Downstream.WorkflowById, workflowId.ToString("D")), cancellationToken);

    public Task<Result<JsonElement>> GetHistoryAsync(
        string entityType,
        string entityId,
        int page,
        int pageSize,
        CancellationToken cancellationToken = default)
    {
        var url = $"{MobileApiConstants.Downstream.WorkflowHistory}?entityType={Uri.EscapeDataString(entityType)}&entityId={Uri.EscapeDataString(entityId)}&page={page}&pageSize={pageSize}";
        return GetRawAsync(url, cancellationToken);
    }

    public Task<Result<JsonElement>> GetMySubmissionsAsync(object body, CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.WorkflowMySubmissions, body, cancellationToken);

    private static string BuildSummaryQuery(string? module, string? entityType)
    {
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(module))
        {
            parts.Add($"module={Uri.EscapeDataString(module.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(entityType))
        {
            parts.Add($"entityType={Uri.EscapeDataString(entityType.Trim())}");
        }

        return parts.Count == 0 ? string.Empty : "?" + string.Join("&", parts);
    }
}

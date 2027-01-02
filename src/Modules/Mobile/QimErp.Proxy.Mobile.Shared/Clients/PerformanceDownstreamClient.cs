using System.Text.Json.Nodes;

namespace QimErp.Proxy.Mobile.Shared.Clients;

public interface IPerformanceDownstreamClient
{
    Task<Result<JsonElement>> GetEssHomeAsync(Guid employeeId, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetReviewsPageAsync(object body, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetTeamReviewsAsync(Guid reviewerEmployeeId, object body, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetReviewAsync(Guid reviewId, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetReviewSummaryAsync(Guid reviewId, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetGoalCategoriesAsync(int page, CancellationToken ct);
    Task<Result<JsonElement>> CreatePersonalGoalAsync(object body, CancellationToken ct);
    Task<Result<JsonElement>> UpdatePersonalProgressAsync(Guid id, object body, CancellationToken ct);
    Task<Result<JsonElement>> GetGoalsAsync(Guid employeeId, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetTeamPlansAsync(object body, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetAppraisalPlanAsync(Guid planId, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetCheckInsPageAsync(Guid employeeId, int pageNumber, int pageSize, CancellationToken ct);
    Task<Result<JsonElement>> GetCheckInAsync(Guid checkInId, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> CreateCheckInAsync(object body, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetFeedback360Async(Guid feedbackId, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetDevelopmentPlanAsync(Guid planId, CancellationToken cancellationToken = default);
}

public sealed class PerformanceDownstreamClient(
    IHttpClientFactory httpClientFactory,
    IHttpContextAccessor httpContextAccessor,
    ILogger<PerformanceDownstreamClient> logger)
    : DownstreamHttpClientBase(httpClientFactory, httpContextAccessor, logger), IPerformanceDownstreamClient
{
    protected override string ClientName => DownstreamClientNames.Performance;

    public Task<Result<JsonElement>> GetEssHomeAsync(Guid employeeId, CancellationToken cancellationToken = default)
        => GetRawAsync(string.Format(MobileApiConstants.Downstream.PerformanceEssHome, employeeId), cancellationToken);

    public Task<Result<JsonElement>> GetReviewsPageAsync(object body, CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.PerformanceReviewsPage, body, cancellationToken);

    public Task<Result<JsonElement>> GetTeamReviewsAsync(Guid reviewerEmployeeId, object body, CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject();
        if (body is JsonElement element && element.ValueKind == JsonValueKind.Object)
        {
            if (JsonNode.Parse(element.GetRawText()) is JsonObject parsed)
            {
                foreach (var (key, value) in parsed)
                {
                    payload[key] = value?.DeepClone();
                }
            }
        }
        else if (body is not null && JsonSerializer.SerializeToNode(body) is JsonObject serialized)
        {
            foreach (var (key, value) in serialized)
            {
                payload[key] = value?.DeepClone();
            }
        }

        if (!HasPropertyIgnoreCase(payload, "pageNumber"))
        {
            payload["pageNumber"] = 1;
        }

        if (!HasPropertyIgnoreCase(payload, "pageSize"))
        {
            payload["pageSize"] = 100;
        }

        RemovePropertyIgnoreCase(payload, "reviewerEmployeeId");
        payload["reviewerEmployeeId"] = reviewerEmployeeId.ToString();

        return PostRawAsync(MobileApiConstants.Downstream.PerformanceReviewsPage, payload, cancellationToken);
    }

    private static bool HasPropertyIgnoreCase(JsonObject obj, string name)
        => obj.Any(kv => kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static void RemovePropertyIgnoreCase(JsonObject obj, string name)
    {
        var keys = obj
            .Where(kv => kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key)
            .ToList();
        foreach (var key in keys)
        {
            obj.Remove(key);
        }
    }

    public Task<Result<JsonElement>> GetReviewAsync(Guid reviewId, CancellationToken cancellationToken = default)
        => GetRawAsync(string.Format(MobileApiConstants.Downstream.PerformanceReview, reviewId), cancellationToken);

    public Task<Result<JsonElement>> GetReviewSummaryAsync(Guid reviewId, CancellationToken cancellationToken = default)
        => GetRawAsync(string.Format(MobileApiConstants.Downstream.PerformanceReviewSummary, reviewId), cancellationToken);

    public Task<Result<JsonElement>> GetGoalCategoriesAsync(int page, CancellationToken ct)
        => PostRawAsync("api/hr/performance/lookups/goal-categories/page",
            new { pageNumber = page, pageSize = 100, isActive = true }, ct);

    public Task<Result<JsonElement>> CreatePersonalGoalAsync(object body, CancellationToken ct)
        => PostRawAsync("api/hr/performance/goals", body, ct);

    public Task<Result<JsonElement>> UpdatePersonalProgressAsync(Guid id, object body, CancellationToken ct)
        => PutRawAsync($"api/hr/performance/goals/{id:D}/progress", body, ct);

    public Task<Result<JsonElement>> GetGoalsAsync(Guid employeeId, CancellationToken cancellationToken = default)
        => GetRawAsync(string.Format(MobileApiConstants.Downstream.PerformanceGoalsForEmployee, employeeId), cancellationToken);

    public Task<Result<JsonElement>> GetTeamPlansAsync(object body, CancellationToken cancellationToken = default)
        => PostRawAsync("api/hr/performance/appraisal-plans/page", body, cancellationToken);

    public Task<Result<JsonElement>> GetAppraisalPlanAsync(Guid planId, CancellationToken cancellationToken = default)
        => GetRawAsync(string.Format(MobileApiConstants.Downstream.PerformanceAppraisalPlan, planId), cancellationToken);

    public Task<Result<JsonElement>> GetCheckInsPageAsync(Guid employeeId, int pageNumber, int pageSize, CancellationToken ct)
        => PostRawAsync(MobileApiConstants.Downstream.PerformanceCheckIns + "/page",
            new { employeeId, pageNumber, pageSize }, ct);

    public Task<Result<JsonElement>> GetCheckInAsync(Guid checkInId, CancellationToken cancellationToken = default)
        => GetRawAsync(string.Format(MobileApiConstants.Downstream.PerformanceCheckIn, checkInId), cancellationToken);

    public Task<Result<JsonElement>> CreateCheckInAsync(object body, CancellationToken cancellationToken = default)
        => PostRawAsync(MobileApiConstants.Downstream.PerformanceCheckIns, body, cancellationToken);

    public Task<Result<JsonElement>> GetFeedback360Async(Guid feedbackId, CancellationToken cancellationToken = default)
        => GetRawAsync(string.Format(MobileApiConstants.Downstream.PerformanceFeedback360, feedbackId), cancellationToken);

    public Task<Result<JsonElement>> GetDevelopmentPlanAsync(Guid planId, CancellationToken cancellationToken = default)
        => GetRawAsync(string.Format(MobileApiConstants.Downstream.PerformanceDevelopmentPlan, planId), cancellationToken);
}

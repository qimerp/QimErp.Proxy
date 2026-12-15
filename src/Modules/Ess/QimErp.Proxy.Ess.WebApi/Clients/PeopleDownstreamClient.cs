namespace QimErp.Proxy.Ess.WebApi.Clients;

public interface IPeopleDownstreamClient
{
    Task<Result<JsonElement>> GetCurrentEmployeeAsync(CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetEmployeeAsync(Guid employeeId, CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetFeedCatchUpAsync(CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetFeedTrendingKudosAsync(CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetFeedQuestionsAsync(CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetFeedFollowSuggestionsAsync(CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetFeedFollowSummaryAsync(CancellationToken cancellationToken = default);
    Task<Result<JsonElement>> GetWeekCelebrationsAsync(CancellationToken cancellationToken = default);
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

    public Task<Result<JsonElement>> GetFeedCatchUpAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(EssApiConstants.Downstream.FeedCatchUp, cancellationToken);

    public Task<Result<JsonElement>> GetFeedTrendingKudosAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(EssApiConstants.Downstream.FeedTrendingKudos, cancellationToken);

    public Task<Result<JsonElement>> GetFeedQuestionsAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(EssApiConstants.Downstream.FeedQuestions, cancellationToken);

    public Task<Result<JsonElement>> GetFeedFollowSuggestionsAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(EssApiConstants.Downstream.FeedFollowSuggestions, cancellationToken);

    public Task<Result<JsonElement>> GetFeedFollowSummaryAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(EssApiConstants.Downstream.FeedFollowSummary, cancellationToken);

    public Task<Result<JsonElement>> GetWeekCelebrationsAsync(CancellationToken cancellationToken = default)
        => GetRawAsync(EssApiConstants.Downstream.DashboardWeekCelebrations, cancellationToken);
}

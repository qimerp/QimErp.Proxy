namespace QimErp.Proxy.Ess.WebApi.Features.Feed;

public static class GetEssFeedBootstrap
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(15);

    public class Query : IRequest<Result<EssFeedBootstrapResponse>> { }

    public class Handler(
        IPeopleDownstreamClient peopleClient,
        IIamDownstreamClient iamClient,
        IProxyReadCache readCache,
        ICurrentUserService currentUser,
        IHttpContextAccessor httpContextAccessor)
        : IRequestHandler<Query, Result<EssFeedBootstrapResponse>>
    {
        public async Task<Result<EssFeedBootstrapResponse>> Handle(Query request, CancellationToken cancellationToken)
        {
            var companyScope = ProxyReadCacheKeys.ResolveCompanyScope(httpContextAccessor.HttpContext);
            var cacheKey = ProxyReadCacheKeys.EssFeedBootstrap(
                currentUser.GetTenantId(),
                currentUser.GetUserId(),
                companyScope);

            var response = await readCache.GetOrCreateAsync(
                cacheKey,
                ComposeAsync,
                CacheTtl,
                cancellationToken,
                shouldCache: static r => r.DegradedSections.Count == 0);
            return Result.WithSuccess(response);
        }

        private static readonly TimeSpan SectionTimeout = TimeSpan.FromSeconds(8);

        private async Task<EssFeedBootstrapResponse> ComposeAsync(CancellationToken cancellationToken)
        {
            var catchUpTask = TrySectionAsync(
                ct => peopleClient.GetFeedCatchUpAsync(ct), "catchUp", cancellationToken);
            var trendingKudosTask = TrySectionAsync(
                ct => peopleClient.GetFeedTrendingKudosAsync(ct), "trendingKudos", cancellationToken);
            var questionsTask = TrySectionAsync(
                ct => peopleClient.GetFeedQuestionsAsync(ct), "questions", cancellationToken);
            var followSuggestionsTask = TrySectionAsync(
                ct => peopleClient.GetFeedFollowSuggestionsAsync(ct), "followSuggestions", cancellationToken);
            var followSummaryTask = TrySectionAsync(
                ct => peopleClient.GetFeedFollowSummaryAsync(ct), "followSummary", cancellationToken);
            var weekCelebrationsTask = TrySectionAsync(
                ct => peopleClient.GetWeekCelebrationsAsync(ct), "weekCelebrations", cancellationToken);
            var accessTask = TrySectionAsync(
                ct => iamClient.GetPermissionsAsync(ct), "access", cancellationToken);
            var viewerTask = TrySectionAsync(
                ct => iamClient.GetMeAsync(ct), "viewer", cancellationToken);

            var sections = await Task.WhenAll(
                catchUpTask,
                trendingKudosTask,
                questionsTask,
                followSuggestionsTask,
                followSummaryTask,
                weekCelebrationsTask,
                accessTask,
                viewerTask);

            var degraded = sections.Where(s => s.Failed).Select(s => s.Section).ToList();
            var bySection = sections.ToDictionary(s => s.Section, s => s.Data);

            return new EssFeedBootstrapResponse
            {
                CatchUp = bySection.GetValueOrDefault("catchUp"),
                TrendingKudos = bySection.GetValueOrDefault("trendingKudos"),
                Questions = bySection.GetValueOrDefault("questions"),
                FollowSuggestions = bySection.GetValueOrDefault("followSuggestions"),
                FollowSummary = bySection.GetValueOrDefault("followSummary"),
                WeekCelebrations = bySection.GetValueOrDefault("weekCelebrations"),
                Access = bySection.GetValueOrDefault("access"),
                Viewer = bySection.GetValueOrDefault("viewer"),
                DegradedSections = degraded
            };
        }

        private static async Task<(string Section, JsonElement? Data, bool Failed)> TrySectionAsync(
            Func<CancellationToken, Task<Result<JsonElement>>> action,
            string section,
            CancellationToken cancellationToken)
        {
            using var sectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            sectionCts.CancelAfter(SectionTimeout);
            try
            {
                var result = await action(sectionCts.Token).WaitAsync(sectionCts.Token);
                if (result is { IsSuccess: true })
                {
                    return (section, result.Data.Clone(), false);
                }

                return (section, null, true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return (section, null, true);
            }
            catch (TimeoutException)
            {
                return (section, null, true);
            }
            catch (HttpRequestException)
            {
                return (section, null, true);
            }
        }
    }
}

public class GetEssFeedBootstrapEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        app.MapGet(EssApiConstants.Url.FeedBootstrap,
                [Authorize] async (ISender sender, CancellationToken cancellationToken) =>
                    (await sender.Send(new GetEssFeedBootstrap.Query(), cancellationToken)).ToIResult())
            .WithTags(EssApiConstants.Tags.Feed)
            .WithName("EssFeedBootstrap")
            .WithSummary("Composed ESS feed bootstrap");
    }
}

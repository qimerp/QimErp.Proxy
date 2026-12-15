using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Ess.WebApi.Clients;
using QimErp.Proxy.Ess.WebApi.Features.Feed;
using QimErp.Proxy.Ess.WebApi.Services;
using QimErp.Proxy.Shared.Caching;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Ess.WebApi.Tests;

public sealed class EssBffCachingAndFeedBootstrapTests
{
    [Fact]
    public async Task CurrentEmployeeResolver_caches_for_60s_keyed_by_tenant_and_user()
    {
        var employeeId = Guid.NewGuid();
        var people = new Mock<IPeopleDownstreamClient>();
        people.Setup(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse($$"""{"id":"{{employeeId}}"}""").RootElement.Clone()));

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(x => x.GetTenantId()).Returns("tenant-1");
        currentUser.Setup(x => x.GetUserId()).Returns("user-1");

        var cache = new RecordingProxyReadCache();
        var resolver1 = new CurrentEmployeeResolver(people.Object, cache, currentUser.Object);
        var resolver2 = new CurrentEmployeeResolver(people.Object, cache, currentUser.Object);

        var first = await resolver1.ResolveAsync();
        var second = await resolver2.ResolveAsync();

        first.Should().Be(employeeId);
        second.Should().Be(employeeId);
        people.Verify(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>()), Times.Once);
        cache.LastKey.Should().Be(ProxyReadCacheKeys.CurrentEmployee("tenant-1", "user-1"));
        cache.LastTtl.Should().Be(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task GetEssFeedBootstrap_skips_cache_when_degraded_and_caches_15s_when_healthy()
    {
        var people = new Mock<IPeopleDownstreamClient>();
        var iam = new Mock<IIamDownstreamClient>();
        var currentUser = new Mock<ICurrentUserService>();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };

        currentUser.Setup(x => x.GetTenantId()).Returns("tenant-a");
        currentUser.Setup(x => x.GetUserId()).Returns("user-a");

        people.Setup(x => x.GetFeedCatchUpAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"unread":2}""").RootElement.Clone()));
        people.Setup(x => x.GetFeedTrendingKudosAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""[{"id":"k1"}]""").RootElement.Clone()));
        people.SetupSequence(x => x.GetFeedQuestionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithFailure<JsonElement>(new Error("down", "questions down"), code: "503"))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""[]""").RootElement.Clone()));
        people.Setup(x => x.GetFeedFollowSuggestionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""[]""").RootElement.Clone()));
        people.Setup(x => x.GetFeedFollowSummaryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"following":3}""").RootElement.Clone()));
        people.Setup(x => x.GetWeekCelebrationsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""[]""").RootElement.Clone()));
        iam.Setup(x => x.GetPermissionsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""["hr.news.read"]""").RootElement.Clone()));
        iam.Setup(x => x.GetMeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"id":"u1","fullName":"Ada"}""").RootElement.Clone()));

        var cache = new RecordingProxyReadCache();
        var handler = new GetEssFeedBootstrap.Handler(
            people.Object,
            iam.Object,
            cache,
            currentUser.Object,
            accessor);

        var degraded = await handler.Handle(new GetEssFeedBootstrap.Query(), CancellationToken.None);
        degraded.IsSuccess.Should().BeTrue();
        degraded.Data.Questions.Should().BeNull();
        degraded.Data.DegradedSections.Should().Equal("questions");

        // Degraded response must NOT be cached; next call re-fetches and caches when healthy.
        var healthy = await handler.Handle(new GetEssFeedBootstrap.Query(), CancellationToken.None);
        var cached = await handler.Handle(new GetEssFeedBootstrap.Query(), CancellationToken.None);

        healthy.IsSuccess.Should().BeTrue();
        healthy.Data.Questions.Should().NotBeNull();
        healthy.Data.DegradedSections.Should().BeEmpty();
        cached.IsSuccess.Should().BeTrue();
        cached.Data.DegradedSections.Should().BeEmpty();
        cache.LastKey.Should().Be(ProxyReadCacheKeys.EssFeedBootstrap("tenant-a", "user-a", ProxyReadCacheKeys.DefaultCompanyScope));
        cache.LastTtl.Should().Be(TimeSpan.FromSeconds(15));
        people.Verify(x => x.GetFeedCatchUpAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    private sealed class RecordingProxyReadCache : IProxyReadCache
    {
        private readonly Dictionary<string, object> _store = new(StringComparer.Ordinal);
        public string? LastKey { get; private set; }
        public TimeSpan? LastTtl { get; private set; }

        public Task<T> GetOrCreateAsync<T>(
            string cacheKey,
            Func<CancellationToken, Task<T>> factory,
            CancellationToken cancellationToken = default)
            => GetOrCreateAsync(cacheKey, factory, TimeSpan.FromSeconds(30), cancellationToken, shouldCache: null);

        public Task<T> GetOrCreateAsync<T>(
            string cacheKey,
            Func<CancellationToken, Task<T>> factory,
            Func<T, bool>? shouldCache,
            CancellationToken cancellationToken = default)
            => GetOrCreateAsync(cacheKey, factory, TimeSpan.FromSeconds(30), cancellationToken, shouldCache);

        public async Task<T> GetOrCreateAsync<T>(
            string cacheKey,
            Func<CancellationToken, Task<T>> factory,
            TimeSpan ttl,
            CancellationToken cancellationToken = default,
            Func<T, bool>? shouldCache = null)
        {
            LastKey = cacheKey;
            LastTtl = ttl;
            if (_store.TryGetValue(cacheKey, out var cached))
            {
                return (T)cached;
            }

            var value = await factory(cancellationToken);
            if (value is not null
                && !EqualityComparer<T>.Default.Equals(value, default)
                && (shouldCache is null || shouldCache(value)))
            {
                _store[cacheKey] = value;
            }

            return value;
        }
    }
}

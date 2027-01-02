using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Moq;
using QFace.Sdk.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;
using QimErp.Proxy.Mobile.WebApi.Features.Feed;
using QimErp.Proxy.Mobile.WebApi.Features.Home;
using QimErp.Proxy.Mobile.WebApi.Services;
using QimErp.Proxy.Shared.Caching;
using QimErp.Shared.Common.Services.Auth;

namespace QimErp.Proxy.Mobile.WebApi.Tests;

public class GetMobileHomeDegradeTests
{
    [Fact]
    public async Task Handle_marks_degraded_sections_when_downstream_fails()
    {
        var performance = new Mock<IPerformanceDownstreamClient>();
        var leave = new Mock<ILeaveDownstreamClient>();
        var workflow = new Mock<IWorkflowDownstreamClient>();
        var payroll = new Mock<IPayrollDownstreamClient>();
        var currentEmployee = new Mock<ICurrentEmployeeResolver>();
        var currentUser = new Mock<ICurrentUserService>();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };

        currentUser.Setup(x => x.GetTenantId()).Returns("tenant-a");
        currentUser.Setup(x => x.GetUserId()).Returns("user-a");
        currentEmployee.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)Guid.NewGuid());

        performance.Setup(x => x.GetEssHomeAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithFailure<JsonElement>(new Error("down", "ess down"), code: "503"));
        leave.Setup(x => x.GetBalanceAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("{\"days\":5}").RootElement));
        workflow.Setup(x => x.GetPendingAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithFailure<JsonElement>(new Error("down", "wf down"), code: "503"));
        payroll.Setup(x => x.GetMySummaryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("{\"net\":1}").RootElement));

        var handler = new GetMobileHome.Handler(
            performance.Object,
            leave.Object,
            workflow.Object,
            payroll.Object,
            currentEmployee.Object,
            new TestProxyReadCache(),
            currentUser.Object,
            accessor);

        var result = await handler.Handle(new GetMobileHome.Query(), CancellationToken.None);
        var second = await handler.Handle(new GetMobileHome.Query(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Data.DegradedSections.Should().Contain(["essHome", "pendingApprovals"]);
        result.Data.LeaveBalance.Should().NotBeNull();
        result.Data.PayrollSummary.Should().NotBeNull();
        second.IsSuccess.Should().BeTrue();
        // Degraded home responses must not be cached.
        leave.Verify(x => x.GetBalanceAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Handle_parallelizes_independent_sections_and_caches_for_30s()
    {
        var performance = new Mock<IPerformanceDownstreamClient>();
        var leave = new Mock<ILeaveDownstreamClient>();
        var workflow = new Mock<IWorkflowDownstreamClient>();
        var payroll = new Mock<IPayrollDownstreamClient>();
        var currentEmployee = new Mock<ICurrentEmployeeResolver>();
        var currentUser = new Mock<ICurrentUserService>();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var cache = new TestProxyReadCache();

        currentUser.Setup(x => x.GetTenantId()).Returns("tenant-a");
        currentUser.Setup(x => x.GetUserId()).Returns("user-a");

        var resolveGate = new TaskCompletionSource<Guid?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var independentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedCount = 0;
        void MarkStarted()
        {
            if (Interlocked.Increment(ref startedCount) == 3)
            {
                independentStarted.TrySetResult();
            }
        }

        currentEmployee.Setup(x => x.ResolveAsync(It.IsAny<CancellationToken>())).Returns(resolveGate.Task);
        performance.Setup(x => x.GetEssHomeAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("{\"ok\":true}").RootElement.Clone()));
        leave.Setup(x => x.GetBalanceAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                MarkStarted();
                return Task.FromResult(Result.WithSuccess(JsonDocument.Parse("{\"days\":5}").RootElement.Clone()));
            });
        workflow.Setup(x => x.GetPendingAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                MarkStarted();
                return Task.FromResult(Result.WithSuccess(JsonDocument.Parse("{\"items\":[]}").RootElement.Clone()));
            });
        payroll.Setup(x => x.GetMySummaryAsync(It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                MarkStarted();
                return Task.FromResult(Result.WithSuccess(JsonDocument.Parse("{\"net\":1}").RootElement.Clone()));
            });

        var handler = new GetMobileHome.Handler(
            performance.Object,
            leave.Object,
            workflow.Object,
            payroll.Object,
            currentEmployee.Object,
            cache,
            currentUser.Object,
            accessor);

        var firstTask = handler.Handle(new GetMobileHome.Query(), CancellationToken.None);
        await independentStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        resolveGate.SetResult(Guid.NewGuid());
        var first = await firstTask;
        var second = await handler.Handle(new GetMobileHome.Query(), CancellationToken.None);

        first.IsSuccess.Should().BeTrue();
        second.IsSuccess.Should().BeTrue();
        cache.LastTtl.Should().Be(TimeSpan.FromSeconds(30));
        leave.Verify(x => x.GetBalanceAsync(It.IsAny<CancellationToken>()), Times.Once);

        var summary = await handler.Handle(new GetMobileHome.Query { SummaryOnly = true }, CancellationToken.None);
        summary.IsSuccess.Should().BeTrue();
        summary.Data.EssHome.Should().BeNull();
        summary.Data.LeaveBalance.Should().NotBeNull();
        summary.Data.DegradedSections.Should().BeEmpty();
        currentEmployee.Verify(x => x.ResolveAsync(It.IsAny<CancellationToken>()), Times.Once);
        leave.Verify(x => x.GetBalanceAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Mobile_CurrentEmployeeResolver_caches_for_60s_per_company_scope()
    {
        var employeeA = Guid.NewGuid();
        var employeeB = Guid.NewGuid();
        var companyA = Guid.NewGuid();
        var companyB = Guid.NewGuid();

        var people = new Mock<IPeopleDownstreamClient>();
        people.SetupSequence(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse($$"""{"id":"{{employeeA}}"}""").RootElement.Clone()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse($$"""{"id":"{{employeeB}}"}""").RootElement.Clone()));

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(x => x.GetTenantId()).Returns("tenant-m");
        currentUser.Setup(x => x.GetUserId()).Returns("user-m");

        var principal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
        [
            new System.Security.Claims.Claim("companyScope", "all"),
        ], "Bearer"));
        var contextA = new DefaultHttpContext { User = principal };
        contextA.Request.Headers["X-Company-Id"] = companyA.ToString("D");
        var contextB = new DefaultHttpContext { User = principal };
        contextB.Request.Headers["X-Company-Id"] = companyB.ToString("D");

        var accessor = new HttpContextAccessor { HttpContext = contextA };
        var cache = new TestProxyReadCache();
        var resolverA1 = new CurrentEmployeeResolver(people.Object, cache, currentUser.Object, accessor);
        var resolverA2 = new CurrentEmployeeResolver(people.Object, cache, currentUser.Object, accessor);

        (await resolverA1.ResolveAsync()).Should().Be(employeeA);
        (await resolverA2.ResolveAsync()).Should().Be(employeeA);
        cache.LastKey.Should().Be(ProxyReadCacheKeys.CurrentEmployee("tenant-m", "user-m", $"id:{companyA:D}"));
        cache.LastTtl.Should().Be(TimeSpan.FromSeconds(60));

        accessor.HttpContext = contextB;
        var resolverB = new CurrentEmployeeResolver(people.Object, cache, currentUser.Object, accessor);
        (await resolverB.ResolveAsync()).Should().Be(employeeB);
        cache.LastKey.Should().Be(ProxyReadCacheKeys.CurrentEmployee("tenant-m", "user-m", $"id:{companyB:D}"));
        people.Verify(x => x.GetCurrentEmployeeAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Mobile_feed_preserves_rich_items_without_exposing_the_page_context()
    {
        var people = new Mock<IPeopleDownstreamClient>();
        var user = new Mock<ICurrentUserService>();
        user.Setup(x => x.GetTenantId()).Returns("tenant-a");
        user.Setup(x => x.GetUserId()).Returns("user-a");
        var page = JsonDocument.Parse("""
            {"viewerEmployeeId":"415fa2bf-6b1d-4ebc-9ecd-caa6e9087d8f","items":[
              {"kind":"Announcement","allowContributions":true,"contributionTotals":[{"currency":"GHS","amount":15}]},
              {"kind":"Poll","poll":{"options":[{"label":"Morning"}]}},
              {"kind":"Survey","survey":{"title":"Workplace"},"surveyId":"survey-id"},
              {"kind":"Birthday","celebrant":{"name":"Lee"},"celebrationDate":"2026-12-31"},
              {"kind":"Question","isAnonymous":true,"authorName":"","author":null}
            ],"nextCursor":"hidden"}
            """).RootElement.Clone();
        people.Setup(x => x.GetFeedAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Result.WithSuccess(page));
        var handler = new GetMobileFeed.Handler(people.Object, new TestProxyReadCache(), user.Object,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() });

        var result = await handler.Handle(new GetMobileFeed.Query(), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Data.GetRawText().Should().Be(page.GetProperty("items").GetRawText());
    }

    [Fact]
    public async Task Mobile_feed_caches_success_for_30s_and_does_not_cache_failure()
    {
        var people = new Mock<IPeopleDownstreamClient>();
        var currentUser = new Mock<ICurrentUserService>();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        currentUser.Setup(x => x.GetTenantId()).Returns("tenant-m");
        currentUser.Setup(x => x.GetUserId()).Returns("user-m");

        var cache = new TestProxyReadCache();
        var handler = new GetMobileFeed.Handler(people.Object, cache, currentUser.Object, accessor);

        people.SetupSequence(x => x.GetFeedAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result.WithFailure<JsonElement>(new Error("down", "unavailable"), code: "503"))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"viewerEmployeeId":null,"items":[{"id":"restricted"}]}""").RootElement.Clone()))
            .ReturnsAsync(Result.WithSuccess(JsonDocument.Parse("""{"viewerEmployeeId":"415fa2bf-6b1d-4ebc-9ecd-caa6e9087d8f","items":[{"id":"n1","feedKind":"Kudos"}],"nextCursor":"private"}""").RootElement.Clone()));

        var failed = await handler.Handle(new GetMobileFeed.Query(), CancellationToken.None);
        var adminOnly = await handler.Handle(new GetMobileFeed.Query(), CancellationToken.None);
        adminOnly.IsFailure.Should().BeTrue();
        var firstSuccess = await handler.Handle(new GetMobileFeed.Query(), CancellationToken.None);
        var cachedSuccess = await handler.Handle(new GetMobileFeed.Query(), CancellationToken.None);

        failed.IsFailure.Should().BeTrue();
        firstSuccess.IsSuccess.Should().BeTrue();
        cachedSuccess.IsSuccess.Should().BeTrue();
        firstSuccess.Data.ValueKind.Should().Be(JsonValueKind.Array);
        cachedSuccess.Data[0].GetProperty("feedKind").GetString().Should().Be("Kudos");
        cache.LastTtl.Should().Be(TimeSpan.FromSeconds(30));
        people.Verify(x => x.GetFeedAsync(It.IsAny<CancellationToken>()), Times.Exactly(3));
    }
}

internal sealed class TestProxyReadCache : IProxyReadCache
{
    private readonly Dictionary<string, object> _store = new(StringComparer.Ordinal);
    public string? LastKey { get; private set; }
    public TimeSpan? LastTtl { get; private set; }
    public List<string> RemovedKeys { get; } = [];
    public List<string> RemovedPatterns { get; } = [];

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

    public Task RemoveAsync(string cacheKey, CancellationToken cancellationToken = default)
    {
        RemovedKeys.Add(cacheKey);
        _store.Remove(cacheKey);
        return Task.CompletedTask;
    }

    public Task RemoveByPatternAsync(string pattern, CancellationToken cancellationToken = default)
    {
        RemovedPatterns.Add(pattern);
        _store.Clear();
        return Task.CompletedTask;
    }
}

using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using QimErp.Proxy.Ess.WebApi.Contracts;
using QimErp.Proxy.Shared.Caching;
using QimErp.Shared.Common.Services.Auth;
using QimErp.Shared.Common.Services.Cache;

namespace QimErp.Proxy.Ess.WebApi.Tests;

public class ProxyReadCacheTests
{
    [Fact]
    public async Task GetOrCreateAsync_same_tenant_user_calls_factory_once_when_enabled()
    {
        var store = new JsonWrappingDistributedCacheService();
        var cache = CreateCache(store, enabled: true, tenantId: "t1", userId: "u1");
        var calls = 0;
        var key = ProxyReadCacheKeys.EssMe("t1", "u1", "all");

        var first = await cache.GetOrCreateAsync(key, _ => { calls++; return Task.FromResult("payload"); });
        var second = await cache.GetOrCreateAsync(key, _ => { calls++; return Task.FromResult("payload"); });

        first.Should().Be("payload");
        second.Should().Be("payload");
        calls.Should().Be(1);
    }

    [Fact]
    public async Task GetOrCreateAsync_different_user_uses_separate_entries()
    {
        var store = new JsonWrappingDistributedCacheService();
        var calls = 0;

        var cacheA = CreateCache(store, enabled: true, tenantId: "t1", userId: "u1");
        var cacheB = CreateCache(store, enabled: true, tenantId: "t1", userId: "u2");
        var keyA = ProxyReadCacheKeys.EssHome("t1", "u1", "all");
        var keyB = ProxyReadCacheKeys.EssHome("t1", "u2", "all");

        await cacheA.GetOrCreateAsync(keyA, _ => { calls++; return Task.FromResult("a"); });
        await cacheB.GetOrCreateAsync(keyB, _ => { calls++; return Task.FromResult("b"); });

        calls.Should().Be(2);
        (await store.ExistsAsync(keyA)).Should().BeTrue();
        (await store.ExistsAsync(keyB)).Should().BeTrue();
    }

    [Fact]
    public async Task GetOrCreateAsync_different_company_scope_uses_separate_entries()
    {
        var store = new JsonWrappingDistributedCacheService();
        var calls = 0;
        var cache = CreateCache(store, enabled: true, tenantId: "t1", userId: "u1");
        var keyA = ProxyReadCacheKeys.EssMe("t1", "u1", "company-a");
        var keyB = ProxyReadCacheKeys.EssMe("t1", "u1", "company-b");

        await cache.GetOrCreateAsync(keyA, _ => { calls++; return Task.FromResult("a"); });
        await cache.GetOrCreateAsync(keyB, _ => { calls++; return Task.FromResult("b"); });

        calls.Should().Be(2);
        keyA.Should().NotBe(keyB);
        (await store.ExistsAsync(keyA)).Should().BeTrue();
        (await store.ExistsAsync(keyB)).Should().BeTrue();
    }

    [Fact]
    public async Task GetOrCreateAsync_cross_tenant_key_skips_cache()
    {
        var store = new JsonWrappingDistributedCacheService();
        var cache = CreateCache(store, enabled: true, tenantId: "tenant-a", userId: "user-a");
        var foreignKey = ProxyReadCacheKeys.EssMe("tenant-b", "user-a", "all");
        var calls = 0;

        await cache.GetOrCreateAsync(foreignKey, _ => { calls++; return Task.FromResult(1); });
        await cache.GetOrCreateAsync(foreignKey, _ => { calls++; return Task.FromResult(2); });

        calls.Should().Be(2);
        (await store.ExistsAsync(foreignKey)).Should().BeFalse();
    }

    [Fact]
    public async Task GetOrCreateAsync_disabled_redis_always_invokes_factory()
    {
        var store = new JsonWrappingDistributedCacheService();
        var cache = CreateCache(store, enabled: false, tenantId: "t1", userId: "u1");
        var key = ProxyReadCacheKeys.EssMe("t1", "u1", "all");
        var calls = 0;

        await cache.GetOrCreateAsync(key, _ => { calls++; return Task.FromResult(1); });
        await cache.GetOrCreateAsync(key, _ => { calls++; return Task.FromResult(2); });

        calls.Should().Be(2);
        (await store.ExistsAsync(key)).Should().BeFalse();
    }

    [Fact]
    public async Task GetOrCreateAsync_empty_tenant_or_user_skips_cache()
    {
        var store = new JsonWrappingDistributedCacheService();
        var cache = CreateCache(store, enabled: true, tenantId: "", userId: "u1");
        var key = ProxyReadCacheKeys.EssMe("", "u1", "all");
        var calls = 0;

        await cache.GetOrCreateAsync(key, _ => { calls++; return Task.FromResult(1); });
        await cache.GetOrCreateAsync(key, _ => { calls++; return Task.FromResult(2); });

        calls.Should().Be(2);
        (await store.ExistsAsync(key)).Should().BeFalse();
    }

    [Fact]
    public async Task GetOrCreateAsync_round_trips_EssMeResponse_JsonElement_fields()
    {
        var store = new JsonWrappingDistributedCacheService();
        var cache = CreateCache(store, enabled: true, tenantId: "t1", userId: "u1");
        var key = ProxyReadCacheKeys.EssMe("t1", "u1", "all");
        var original = new EssMeResponse
        {
            User = JsonDocument.Parse("""{"email":"a@b.c","name":"Ada"}""").RootElement.Clone(),
            Employee = JsonDocument.Parse("""{"id":"11111111-1111-1111-1111-111111111111"}""").RootElement.Clone(),
            DegradedSections = []
        };
        var calls = 0;

        var first = await cache.GetOrCreateAsync(key, _ => { calls++; return Task.FromResult(original); });
        var second = await cache.GetOrCreateAsync(key, _ =>
        {
            calls++;
            return Task.FromResult(new EssMeResponse());
        });

        calls.Should().Be(1);
        first.User!.Value.GetProperty("email").GetString().Should().Be("a@b.c");
        second.User!.Value.GetProperty("email").GetString().Should().Be("a@b.c");
        second.Employee!.Value.GetProperty("id").GetString().Should().Be("11111111-1111-1111-1111-111111111111");
    }

    [Fact]
    public async Task GetOrCreateAsync_round_trips_EssHomeResponse_JsonElement_fields()
    {
        var store = new JsonWrappingDistributedCacheService();
        var cache = CreateCache(store, enabled: true, tenantId: "t1", userId: "u1");
        var key = ProxyReadCacheKeys.EssHome("t1", "u1", "company-a");
        var original = new EssHomeResponse
        {
            EssHome = JsonDocument.Parse("""{"goals":2}""").RootElement.Clone(),
            LeaveBalance = JsonDocument.Parse("""{"days":5}""").RootElement.Clone(),
            PendingApprovals = JsonDocument.Parse("""{"items":[]}""").RootElement.Clone(),
            PayrollSummary = JsonDocument.Parse("""{"net":100}""").RootElement.Clone(),
            DegradedSections = ["pendingApprovals"]
        };
        var calls = 0;

        var first = await cache.GetOrCreateAsync(key, _ => { calls++; return Task.FromResult(original); });
        var second = await cache.GetOrCreateAsync(key, _ =>
        {
            calls++;
            return Task.FromResult(new EssHomeResponse());
        });

        calls.Should().Be(1);
        first.LeaveBalance!.Value.GetProperty("days").GetInt32().Should().Be(5);
        second.EssHome!.Value.GetProperty("goals").GetInt32().Should().Be(2);
        second.PayrollSummary!.Value.GetProperty("net").GetInt32().Should().Be(100);
        second.DegradedSections.Should().Contain("pendingApprovals");
    }

    [Fact]
    public void ResolveCompanyScope_reads_company_id_header()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-Company-Id"] = "co-1";
        context.Request.Headers["X-Company-Scope"] = "narrow";

        ProxyReadCacheKeys.ResolveCompanyScope(context).Should().Be("co-1");
        ProxyReadCacheKeys.ResolveCompanyScope(null).Should().Be(ProxyReadCacheKeys.AllCompanies);
    }

    private static ProxyReadCache CreateCache(
        JsonWrappingDistributedCacheService store,
        bool enabled,
        string tenantId,
        string userId)
    {
        var currentUser = new Mock<ICurrentUserService>();
        currentUser.Setup(x => x.GetTenantId()).Returns(tenantId);
        currentUser.Setup(x => x.GetUserId()).Returns(userId);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RedisCache:Enabled"] = enabled ? "true" : "false"
            })
            .Build();

        return new ProxyReadCache(
            store,
            currentUser.Object,
            configuration,
            Options.Create(new ProxyReadCacheOptions { DefaultTtlSeconds = 30 }),
            NullLogger<ProxyReadCache>.Instance);
    }

    private sealed class JsonWrappingDistributedCacheService : IDistributedCacheService
    {
        private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);

        public Task<T?> GetAsync<T>(string key) => GetAsync<T>(key, null);

        public Task<T?> GetAsync<T>(string key, string? region = null)
        {
            if (!_store.TryGetValue(FullKey(key, region), out var json))
                return Task.FromResult<T?>(default);

            return Task.FromResult(JsonSerializer.Deserialize<T>(json));
        }

        public Task SetAsync<T>(string key, T value, TimeSpan? expiration = null)
            => SetAsync(key, value, expiration, null);

        public Task SetAsync<T>(string key, T value, TimeSpan? expiration = null, string? region = null)
        {
            _store[FullKey(key, region)] = JsonSerializer.Serialize(value);
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string key) => RemoveAsync(key, null);

        public Task RemoveAsync(string key, string? region = null)
        {
            _store.Remove(FullKey(key, region));
            return Task.CompletedTask;
        }

        public Task RemoveByPatternAsync(string pattern) => RemoveByPatternAsync(pattern, null);

        public Task RemoveByPatternAsync(string pattern, string? region = null) => Task.CompletedTask;

        public Task<bool> ExistsAsync(string key) => ExistsAsync(key, null);

        public Task<bool> ExistsAsync(string key, string? region = null)
            => Task.FromResult(_store.ContainsKey(FullKey(key, region)));

        public Task<T> GetOrSetAsync<T>(string key, Func<Task<T>> factory, TimeSpan? expiration = null)
            => GetOrSetAsync(key, factory, expiration, null);

        public async Task<T> GetOrSetAsync<T>(string key, Func<Task<T>> factory, TimeSpan? expiration = null, string? region = null)
        {
            var existing = await GetAsync<T>(key, region);
            if (existing is not null && !EqualityComparer<T>.Default.Equals(existing, default))
                return existing;

            var value = await factory();
            await SetAsync(key, value, expiration, region);
            return value;
        }

        private static string FullKey(string key, string? region)
            => string.IsNullOrWhiteSpace(region) ? key : $"{region}:{key}";
    }
}

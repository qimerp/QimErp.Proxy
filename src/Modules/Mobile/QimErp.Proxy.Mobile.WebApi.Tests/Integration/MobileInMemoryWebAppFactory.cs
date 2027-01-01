using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using QimErp.Shared.Common.Services.Cache;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public sealed class MobileInMemoryWebAppFactory : WebApplicationFactory<Program>
{
    static MobileInMemoryWebAppFactory()
    {
        Environment.SetEnvironmentVariable(
            "Jwt__Secret",
            "mobile-proxy-test-signing-key-not-for-production-use-0123456789");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.UseEnvironment("Test");

        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RedisCache:Enabled"] = "true",
                ["RedisCache:ConnectionString"] = "in-memory",
                ["ProxyReadCache:DefaultTtlSeconds"] = "30",
                ["Jwt:Secret"] = "mobile-proxy-test-signing-key-not-for-production-use-0123456789",
            });
        });

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDistributedCache>();
            services.RemoveAll<IDistributedCacheService>();
            services.AddSingleton<IMemoryCache, MemoryCache>();
            services.AddSingleton<IDistributedCache>(_ =>
                new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
            services.AddSingleton<IDistributedCacheService, InMemoryDistributedCacheService>();
        });
    }

    private sealed class InMemoryDistributedCacheService : IDistributedCacheService
    {
        private readonly ConcurrentDictionary<string, string> _store = new(StringComparer.Ordinal);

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
            _store.TryRemove(FullKey(key, region), out _);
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

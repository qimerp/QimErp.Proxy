using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace QimErp.Proxy.Ess.WebApi.Tests.Integration;

public sealed class EssInMemoryWebAppFactory : WebApplicationFactory<Program>
{
    static EssInMemoryWebAppFactory()
    {
        Environment.SetEnvironmentVariable(
            "Jwt__Secret",
            "ess-proxy-test-signing-key-not-for-production-use-0123456789");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.UseEnvironment("Test");

        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RedisCache:Enabled"] = "false",
                ["RedisCache:ConnectionString"] = "in-memory",
                ["ProxyReadCache:DefaultTtlSeconds"] = "30",
                ["Jwt:Secret"] = "ess-proxy-test-signing-key-not-for-production-use-0123456789",
            });
        });

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDistributedCache>();
            services.AddSingleton<IMemoryCache, MemoryCache>();
            services.AddSingleton<IDistributedCache>(_ =>
                new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())));
        });
    }
}

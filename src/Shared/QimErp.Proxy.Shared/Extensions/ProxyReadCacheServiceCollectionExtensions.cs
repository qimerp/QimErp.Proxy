using QimErp.Proxy.Shared.Caching;

namespace QimErp.Proxy.Shared.Extensions;

public static class ProxyReadCacheServiceCollectionExtensions
{
    public static IServiceCollection AddProxyReadCache(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ProxyReadCacheOptions>(configuration.GetSection(ProxyReadCacheOptions.SectionName));
        services.AddScoped<IProxyReadCache, ProxyReadCache>();
        return services;
    }
}

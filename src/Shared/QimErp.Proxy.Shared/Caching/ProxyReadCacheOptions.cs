namespace QimErp.Proxy.Shared.Caching;

public sealed class ProxyReadCacheOptions
{
    public const string SectionName = "ProxyReadCache";

    public int DefaultTtlSeconds { get; set; } = 30;
}

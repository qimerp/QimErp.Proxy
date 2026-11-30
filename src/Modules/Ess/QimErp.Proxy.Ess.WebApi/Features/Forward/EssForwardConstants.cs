namespace QimErp.Proxy.Ess.WebApi.Features.Forward;

public static class EssForwardConstants
{
    public const long BodyLimitBytes = 26 * 1024 * 1024;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan MultipartTimeout = TimeSpan.FromSeconds(120);

    public static readonly HashSet<string> AllowedMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "GET", "POST", "PUT", "PATCH", "DELETE"
    };
}

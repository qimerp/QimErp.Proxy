namespace QimErp.Proxy.Shared.Extensions;

public static class DownstreamClientRegistrationExtensions
{
    public static IHttpClientBuilder RegisterClient(
        this IServiceCollection services,
        string name,
        string baseUrl,
        int timeoutSeconds)
    {
        return services.AddHttpClient(name, client =>
        {
            if (!string.IsNullOrWhiteSpace(baseUrl))
            {
                client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
            }

            client.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        });
    }
}

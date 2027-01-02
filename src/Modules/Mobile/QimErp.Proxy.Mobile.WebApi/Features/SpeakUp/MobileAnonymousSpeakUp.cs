using System.Net.Http.Headers;

namespace QimErp.Proxy.Mobile.WebApi.Features.SpeakUp;

public sealed class MobileAnonymousSpeakUp : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        foreach (var action in new[] { "submit", "lookup", "message" })
        {
            app.MapPost("/api/mobile/speakup/" + action,
                (HttpContext context, [FromServices] AnonymousSpeakUpTransport transport) =>
                    transport.ExecuteAsync(context, action))
                .AllowAnonymous()
                .WithMetadata(AnonymousRequestMetadata.Instance, new AnonymousOperation())
                .RequireRateLimiting(MobileApiConstants.RateLimiting.AnonymousAuthPolicy)
                .WithTags("Mobile.SpeakUp")
                .WithName("MobileAnonymousSpeakUp_" + action);
        }
    }

    internal sealed class AnonymousOperation { }
}

public static class MobileAnonymousSpeakUpExtensions
{
    public static IServiceCollection AddMobileAnonymousSpeakUp(this IServiceCollection services)
    {
        return services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var address = config["Downstream:Iam"];
            return new AnonymousSpeakUpTransport(address, new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                ActivityHeadersPropagator = null,
                PooledConnectionLifetime = TimeSpan.FromMinutes(3),
                MaxResponseHeadersLength = 16
            }, () => config.GetValue<bool>("SpeakUp:AnonymousDomainVerified") && config["Downstream:Iam"] == address);
        });
    }

    public static IApplicationBuilder UseMobileAnonymousSpeakUp(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (context.GetEndpoint()?.Metadata.GetMetadata<MobileAnonymousSpeakUp.AnonymousOperation>() is null)
            {
                await next(context);
                return;
            }

            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            if (!AnonymousSpeakUpContract.ValidHeaders(context.Request) ||
                context.User.Identity?.IsAuthenticated == true)
            {
                await AnonymousSpeakUpContract.Error(400).ExecuteAsync(context);
                return;
            }

            var headers = context.Request.Headers;
            foreach (var key in headers.Keys.ToArray())
            {
                if (!Keep.Contains(key)) headers.Remove(key);
            }
            await next(context);
        });

    private static readonly HashSet<string> Keep = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Content-Type", "Content-Length", "Transfer-Encoding", "X-Tenant-Domain"
    };
}

public sealed class AnonymousSpeakUpTransport : IDisposable
{
    private const int MaxRequest = 32 * 1024;
    private const int MaxResponse = 2 * 1024 * 1024;
    private readonly HttpClient _client;

    private readonly Func<bool> _enabled;
    public bool Available => _client.BaseAddress is not null && _enabled();

    public AnonymousSpeakUpTransport(string? address, HttpMessageHandler handler, Func<bool> enabled)
    {
        _enabled = enabled;
        _client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
        if (Uri.TryCreate(address?.TrimEnd('/') + "/", UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0)
            _client.BaseAddress = uri;
    }

    public void Dispose() => _client.Dispose();

    public async Task<IResult> ExecuteAsync(HttpContext context, string action)
    {
        var request = context.Request;
        if (!Available) return AnonymousSpeakUpContract.Error(503);
        if (context.User.Identity?.IsAuthenticated == true ||
            !AnonymousSpeakUpContract.ValidHeaders(request)) return AnonymousSpeakUpContract.Error(400);
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var media) ||
            !string.Equals(media.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            media.Parameters.Any(p => !string.Equals(p.Name, "charset", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(p.Value?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase)))
            return AnonymousSpeakUpContract.Error(415);
        if (request.ContentLength is > MaxRequest) return AnonymousSpeakUpContract.Error(413);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var sent = false;
        try
        {
            var bytes = await BoundedAsync(request.Body, MaxRequest, ct);
            if (bytes is null) return AnonymousSpeakUpContract.Error(413);
            var payload = AnonymousSpeakUpContract.Request(action, bytes);
            if (payload is null) return AnonymousSpeakUpContract.Error(400);
            if (!Available) return AnonymousSpeakUpContract.Error(503);
            sent = true;
            return await SendAsync(action, request.Headers["X-Tenant-Domain"].ToString(), payload, ct);
        }
        catch (Exception) when (!context.RequestAborted.IsCancellationRequested)
        {
            return AnonymousSpeakUpContract.Error(sent ? 502 : 400);
        }
    }

    private async Task<IResult> SendAsync(string action, string domain, byte[] payload, CancellationToken ct)
    {
        using var suppression = OpenTelemetry.SuppressInstrumentationScope.Begin();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"api/governance/speakup/{action}")
        {
            Content = new ByteArrayContent(payload)
        };
        request.Headers.Add("X-Tenant-Domain", domain);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var status = (int)response.StatusCode;
        if (status is not (200 or 201))
            return AnonymousSpeakUpContract.Error(status is 400 or 401 or 403 or 409 or 429 ? status : 502);
        if (response.Content.Headers.ContentLength is > MaxResponse ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            return AnonymousSpeakUpContract.Error(502);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var bytes = await BoundedAsync(stream, MaxResponse, ct);
        if (bytes is null) return AnonymousSpeakUpContract.Error(502);
        var data = AnonymousSpeakUpContract.Project(action, bytes);
        return Results.Json(new { isSuccess = true, data }, statusCode: action == "submit" ? 201 : 200);
    }

    private static async Task<byte[]?> BoundedAsync(Stream stream, int maximum, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maximum) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}

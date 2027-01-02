using System.Net;
using System.Net.Mail;

namespace QimErp.Proxy.Mobile.WebApi.Features.Auth;

public sealed class MobileForgotPasswordEndpoint : ICarterModule
{
    public void AddRoutes(IEndpointRouteBuilder app)
    {
        var recovery = MobileForgotPassword.Create(app.ServiceProvider);
        app.MapPost("/api/mobile/auth/forgot-password", async (HttpContext http, CancellationToken ct) =>
            {
                MobileResponseHeaders.ApplyNoStore(http.Response);
                return (await recovery.RequestAsync(http.Request, ct)).ToMobileIResult();
            })
            .AllowAnonymous()
            .WithMetadata(AnonymousRequestMetadata.Instance)
            .RequireRateLimiting(MobileApiConstants.RateLimiting.AnonymousAuthPolicy)
            .WithTags(MobileApiConstants.Tags.Auth)
            .WithName("MobileForgotPassword");
    }
}

internal sealed class MobileForgotPassword(HttpClient client)
{
    private const string Acknowledgement = "If an account exists for that email, we've sent a password reset link.";
    private const int MaxBytes = 4096;

    internal static MobileForgotPassword Create(IServiceProvider services)
    {
        // The shared forwarding chain can attach correlation and idempotency headers.
        var handler = services.GetKeyedService<HttpMessageHandler>("MobileForgotPassword") ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ActivityHeadersPropagator = null,
            PooledConnectionLifetime = TimeSpan.FromMinutes(3)
        };
        var transport = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = 16 * 1024
        };
        services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped.Register(transport.Dispose);
        var address = services.GetRequiredService<IConfiguration>()["Downstream:Iam"];
        if (Uri.TryCreate(address?.TrimEnd('/') + "/", UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0)
            transport.BaseAddress = uri;
        return new MobileForgotPassword(transport);
    }

    internal async Task<Result<JsonElement>> RequestAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.QueryString.HasValue || !request.HasJsonContentType() ||
            request.Headers.ContainsKey("Content-Encoding")) return Fail("400");
        if (request.ContentLength > MaxBytes) return Fail("413");

        var bytes = new byte[MaxBytes + 1];
        try
        {
            var size = await request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, ct);
            if (size > MaxBytes) return Fail("413");
            using var doc = JsonDocument.Parse(bytes.AsMemory(0, size), new JsonDocumentOptions { MaxDepth = 2 });
            if (!TryRead(doc.RootElement, out var domain, out var email)) return Fail("400");
            return await SubmitAsync(domain, email, ct);
        }
        catch (JsonException) { return Fail("400"); }
        catch (InvalidOperationException) { return Fail("400"); }
        catch (IOException) { return Fail("400"); }
    }

    private static bool TryRead(JsonElement row, out string domain, out string email)
    {
        domain = email = string.Empty;
        if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Count() != 2 ||
            !row.TryGetProperty("domain", out var slug) || slug.ValueKind != JsonValueKind.String ||
            !row.TryGetProperty("email", out var address) || address.ValueKind != JsonValueKind.String ||
            !PlatformDownstreamClient.TryNormalizeTenantDomain(slug.GetString(), out domain)) return false;
        email = address.GetString()!;
        return email.Length is > 0 and <= 256 && !email.Any(char.IsWhiteSpace) && !email.Any(char.IsControl) &&
            MailAddress.TryCreate(email, out var parsed) && parsed.Address == email;
    }

    private async Task<Result<JsonElement>> SubmitAsync(string domain, string email, CancellationToken ct)
    {
        if (client.BaseAddress is null) return Fail("503");
        try
        {
            using var suppression = OpenTelemetry.SuppressInstrumentationScope.Begin();
            using var call = new HttpRequestMessage(HttpMethod.Post, "api/auth/forgot-password")
            {
                Content = JsonContent.Create(new { domain, email })
            };
            using var response = await client.SendAsync(call, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests) return Fail("429");
            if (response.StatusCode != HttpStatusCode.OK) return Fail("502");
            var result = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (!result.TryGetProperty("isSuccess", out var success) || success.ValueKind != JsonValueKind.True ||
                result.TryGetProperty("isFailure", out var failed) && failed.ValueKind != JsonValueKind.False ||
                !result.TryGetProperty("data", out var data) || data.GetString() != Acknowledgement)
                return Fail("502");
            return Result.WithSuccess(JsonSerializer.SerializeToElement(new { accepted = true }));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Fail("504"); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return Fail("502"); }
    }

    private static Result<JsonElement> Fail(string code) => Result.WithFailure<JsonElement>(
        new Error("Recovery.Unconfirmed", "Unable to confirm this request."), code: code);
}

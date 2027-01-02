using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public sealed class MobileForgotPasswordTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    private const string Route = "/api/mobile/auth/forgot-password";
    private const string Generic = "If an account exists for that email, we've sent a password reset link.";

    [Theory]
    [InlineData(200, Generic, 200)]
    [InlineData(200, "account detail", 502)]
    [InlineData(503, "account detail", 502)]
    [InlineData(302, "account detail", 502)]
    public async Task Forwards_only_workspace_and_email_once_and_requires_generic_acknowledgement(
        int status, string message, int expected)
    {
        var stub = new Stub(status, message);
        using var client = Client(stub);
        client.DefaultRequestHeaders.Add("X-Company-Id", Guid.NewGuid().ToString());
        client.DefaultRequestHeaders.Add("X-Tenant-Id", "other");
        client.DefaultRequestHeaders.Add("Cookie", "tracking=test");
        client.DefaultRequestHeaders.Add("Idempotency-Key", "test");
        client.DefaultRequestHeaders.Add("X-Device-Id", "fixture");
        using var response = await client.PostAsJsonAsync(Route, new { domain = "Sample-Team", email = "demo@example.invalid" });
        stub.Calls.Should().Be(1);
        stub.Path.Should().Be("/api/auth/forgot-password");
        stub.Headers.Should().BeEmpty();
        stub.Body.Should().Be("""{"domain":"sample-team","email":"demo@example.invalid"}""");
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        ((int)response.StatusCode).Should().Be(expected);
        var text = await response.Content.ReadAsStringAsync();
        text.Should().NotContain("demo@").And.NotContain("sample-team").And.NotContain(message);
        if (expected == 200)
        {
            var data = JsonSerializer.Deserialize<JsonElement>(text).GetProperty("data");
            data.GetRawText().Should().Be("""{"accepted":true}""");
        }
    }

    [Theory]
    [InlineData("{\"email\":\"demo@example.invalid\"}")]
    [InlineData("{\"email\":\"demo@example.invalid\",\"domain\":\"example.com\"}")]
    [InlineData("{\"email\":\"demo@example.invalid\",\"domain\":\"demo\",\"userId\":1}")]
    [InlineData("{\"email\":\"demo@example.invalid\",\"domain\":\"demo\",\"domain\":\"other\"}")]
    [InlineData("{\"email\":\"not-an-address\",\"domain\":\"demo\"}")]
    public async Task Invalid_or_ambiguous_request_never_leaves_the_proxy(string json)
    {
        var stub = new Stub(200, Generic);
        using var client = Client(stub);
        using var response = await client.PostAsync(Route, new StringContent(json, Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        stub.Calls.Should().Be(0);
    }

    private HttpClient Client(Stub stub) => factory.WithWebHostBuilder(b =>
    {
        b.UseSetting("Downstream:Iam", "https://platform.invalid");
        b.ConfigureTestServices(s => s.AddKeyedSingleton<HttpMessageHandler>("MobileForgotPassword", stub));
    }).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private sealed class Stub(int status, string message) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? Path { get; private set; }
        public string? Body { get; private set; }
        public string[] Headers { get; private set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Path = request.RequestUri?.PathAndQuery;
            Headers = request.Headers.Select(h => h.Key).ToArray();
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = JsonContent.Create(new { isSuccess = true, data = message, extra = "account detail" })
            };
        }
    }
}

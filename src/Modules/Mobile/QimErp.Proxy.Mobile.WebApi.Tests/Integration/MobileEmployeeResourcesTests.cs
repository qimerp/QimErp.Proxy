using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public sealed class MobileEmployeeResourcesTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    private static readonly Guid Company = Guid.NewGuid(), Self = Guid.NewGuid(), Meeting = Guid.NewGuid();
    private const string Root = "/api/mobile/";

    [Fact]
    public async Task Meetings_use_only_the_current_dashboard_and_support_hides_clinical_and_unsafe_fields()
    {
        using var client = Create("");
        using var list = await client.GetAsync(Root + "meetings");
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        list.Headers.CacheControl?.NoStore.Should().BeTrue();
        var raw = await list.Content.ReadAsStringAsync();
        raw.Should().NotContain("private").And.NotContain("virtualUrl");
        var row = JsonSerializer.Deserialize<JsonElement>(raw).GetProperty("data")[0];
        row.GetProperty("id").GetGuid().Should().Be(Meeting);
        row.GetProperty("myRsvpStatus").GetString().Should().Be("Going");
        using var one = await client.GetAsync(Root + $"meetings/{Meeting}");
        one.StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await one.Content.ReadFromJsonAsync<JsonElement>();
        detail.GetProperty("data").GetProperty("id").GetGuid().Should().Be(Meeting);
        using var other = await client.GetAsync(Root + $"meetings/{Guid.NewGuid()}");
        other.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var support = await client.GetAsync(Root + "wellbeing");
        support.StatusCode.Should().Be(HttpStatusCode.OK);
        support.Headers.CacheControl?.NoStore.Should().BeTrue();
        var result = await support.Content.ReadAsStringAsync();
        result.Should().NotContain("private").And.NotContain("highRiskContacts").And.Contain("https://example.org/support");
        JsonSerializer.Deserialize<JsonElement>(result).GetProperty("data").GetProperty("resources").GetArrayLength().Should().Be(1);
    }

    [Theory]
    [InlineData("meetings", "company", HttpStatusCode.Forbidden)]
    [InlineData("wellbeing", "employee", HttpStatusCode.Forbidden)]
    [InlineData("meetings?employeeId=other", "override", HttpStatusCode.BadRequest)]
    [InlineData("meetings", "invalid", HttpStatusCode.BadGateway)]
    [InlineData("wellbeing", "wrong", HttpStatusCode.Forbidden)]
    public async Task Rejects_unauthorised_and_malformed_records(string route, string mode, HttpStatusCode expected)
    {
        using var client = Create(mode);
        if (mode == "company") client.DefaultRequestHeaders.Add("X-Company-Id", Guid.NewGuid().ToString());
        using var response = await client.GetAsync(Root + route);
        response.StatusCode.Should().Be(expected);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("private");
    }

    private HttpClient Create(string mode)
    {
        var client = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(new Stub(mode));
        })).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list", companyIds: Company.ToString(), defaultCompanyId: Company.ToString());
        return client;
    }

    private sealed class Stub(string mode) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("http://downstream.test/") };
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Method.Should().Be(HttpMethod.Get);
            request.Headers.Authorization.Should().NotBeNull();
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            var path = request.RequestUri!.PathAndQuery;
            object data;
            if (path == "/api/hr/employees/me") data = new { id = Self };
            else if (path == $"/api/hr/employees/{Self}") data = new { id = mode == "employee" ? Guid.NewGuid() : Self };
            else if (path == "/api/hr/dashboard/upcoming-events")
                data = new[] { new {
                    id = Meeting, title = "Weekly update", startAt = DateTime.UtcNow.AddDays(1),
                    isVirtual = true, myRsvpStatus = "Going", goingCount = mode == "invalid" ? -1 : 3,
                    virtualUrl = "private", teamsMeetingUrl = "private"
                }};
            else if (path == "/api/hr/engagement/clinical-wellbeing/settings")
                data = new { helplineNumbers = "Support", eapDeepLink = "https://example.org/support", highRiskContacts = "private" };
            else if (path == "/api/hr/engagement/clinical-wellbeing/resources")
                data = new[] { "https://example.org/help", "javascript:private", "https://private@host.example/", "https://127.0.0.1/private",
                    "https://support.example.org/?token=private" }.Select(url => new {
                    id = Guid.NewGuid(), title = "Help", locale = "en", category = "General", url,
                    companyId = mode == "wrong" ? Guid.NewGuid() : Company
                });
            else throw new InvalidOperationException("Unexpected downstream request.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { isSuccess = true, data }) });
        }
    }
}

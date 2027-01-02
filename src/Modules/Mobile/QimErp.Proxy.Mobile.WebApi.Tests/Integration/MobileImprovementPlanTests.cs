using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public sealed class MobileImprovementPlanTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    private const string Route = "/api/mobile/performance/improvement-plans";
    private const string Downstream = "/api/hr/performance/pip/enrollments";
    private static readonly Guid Company = Guid.NewGuid();
    private static readonly Guid Self = Guid.NewGuid();
    private static readonly Guid Plan = Guid.NewGuid();
    private static readonly Guid Draft = Guid.NewGuid();

    [Fact]
    public async Task Only_my_shared_enrollment_is_returned_without_manager_notes_or_scores()
    {
        var calls = new List<string>();
        using var client = Create(calls);
        using var list = await client.GetAsync(Route);
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        list.Headers.CacheControl?.NoStore.Should().BeTrue();
        var raw = await list.Content.ReadAsStringAsync();
        raw.Should().NotContain("private").And.NotContain(Self.ToString()).And.NotContain(Draft.ToString());
        using var results = JsonDocument.Parse(raw);
        results.RootElement.GetProperty("data").GetArrayLength().Should().Be(1);
        using var detail = await client.GetAsync($"{Route}/{Plan:D}");
        detail.StatusCode.Should().Be(HttpStatusCode.OK);
        detail.Headers.CacheControl?.NoStore.Should().BeTrue();
        var json = await detail.Content.ReadAsStringAsync();
        json.Should().NotContain("private").And.NotContain("finalScore").And.NotContain("employee");
        using var parsed = JsonDocument.Parse(json);
        var data = parsed.RootElement.GetProperty("data");
        data.GetProperty("activities")[0].GetProperty("status").GetString().Should().Be("NotStarted");
        data.GetProperty("reviewCount").GetInt32().Should().Be(1);
        calls.Count(p => p == Downstream + "?scope=mine").Should().Be(2);
    }

    [Theory]
    [InlineData("foreign", HttpStatusCode.Forbidden)]
    [InlineData("manager", HttpStatusCode.NotFound)]
    [InlineData("draft", HttpStatusCode.NotFound)]
    [InlineData("company", HttpStatusCode.Forbidden)]
    [InlineData("override", HttpStatusCode.BadRequest)]
    public async Task Never_exposes_foreign_manager_only_or_draft_plans(string mode, HttpStatusCode status)
    {
        var calls = new List<string>();
        using var client = Create(calls, mode);
        if (mode == "company") client.DefaultRequestHeaders.Add("X-Company-Id", Guid.NewGuid().ToString());
        var id = mode == "draft" ? Draft : Plan;
        var query = mode == "override" ? "?scope=team" : "";
        using var response = await client.GetAsync($"{Route}/{id:D}{query}");
        response.StatusCode.Should().Be(status);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("private");
        if (mode is "company" or "override") calls.Should().BeEmpty();
        if (mode != "manager") calls.Should().NotContain(Downstream + "/" + id);
    }

    private HttpClient Create(List<string> calls, string mode = "")
    {
        var stub = new Stub(calls, mode);
        var client = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(stub);
            })).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list", companyIds: Company.ToString(), defaultCompanyId: Company.ToString());
        return client;
    }

    private sealed class Stub(List<string> calls, string mode) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("http://downstream.test/") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            calls.Add(path);
            if (request.Method != HttpMethod.Get || request.Headers.Authorization is null ||
                request.Headers.GetValues("X-Company-Id").Single() != Company.ToString())
                throw new InvalidOperationException("Invalid outbound request.");
            object data;
            if (path == "/api/hr/employees/me" || path == $"/api/hr/employees/{Self:D}")
                data = new { id = Self };
            else if (path == Downstream + "?scope=mine")
                data = new object[] {
                    new { id = Draft, employeeId = Self, status = "draft" },
                    new {
                        id = Plan, employeeId = mode == "foreign" ? Guid.NewGuid() : Self,
                        planName = "Follow-up", startDate = "2027-01-10", endDate = "2027-02-10",
                        nextReviewDate = "2027-01-17", status = "inProgress", progressStatus = "onTrack",
                        acknowledged = true, reviewCount = 1, outcomeNote = "private"
                    }
                };
            else if (path == $"{Downstream}/{Plan:D}")
                data = new {
                    id = Plan, employee = new { id = Self }, access = new { isEmployee = mode != "manager", isManager = true },
                    planName = "Follow-up", startDate = "2027-01-10", endDate = "2027-02-10",
                    nextReviewDate = "2027-01-17", status = "InProgress", progressStatus = "OnTrack",
                    acknowledged = true, reviewsDone = 1, reviewsExpected = 4, reviewFrequency = "weekly",
                    activities = new[] { new { name = "Review", evidenceRequired = false } },
                    activityStatuses = new[] { "notStarted" }, resources = Array.Empty<object>(),
                    finalScore = 99, remarks = "private", trail = "private", evidenceItems = "private"
                };
            else throw new InvalidOperationException("Unexpected endpoint.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { isSuccess = true, data }), Encoding.UTF8, "application/json")
            });
        }
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public sealed class MobileCheckInHistoryTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    private const string Route = "/api/mobile/performance/check-ins";
    private const string Upstream = "/api/hr/performance/check-ins";
    private static readonly Guid Company = Guid.NewGuid();
    private static readonly Guid Self = Guid.NewGuid();
    private static readonly Guid Entry = Guid.NewGuid();
    private static readonly Guid Goal = Guid.NewGuid();

    [Theory]
    [InlineData("ok", HttpStatusCode.OK, HttpStatusCode.OK)]
    [InlineData("foreign", HttpStatusCode.Forbidden, HttpStatusCode.NotFound)]
    [InlineData("company", HttpStatusCode.Forbidden, HttpStatusCode.NotFound)]
    [InlineData("tenant", HttpStatusCode.Forbidden, HttpStatusCode.NotFound)]
    [InlineData("override", HttpStatusCode.BadRequest, HttpStatusCode.BadRequest)]
    public async Task Reads_bind_page_and_detail_to_the_caller(string mode, HttpStatusCode listCode, HttpStatusCode detailCode)
    {
        var stub = new Stub(mode);
        using var client = Create(stub);
        var query = mode == "override" ? $"?employeeId={Self}" : "";
        using var page = await client.GetAsync(Route + (query == "" ? "?pageNumber=2" : query));
        using var detail = await client.GetAsync($"{Route}/{Entry:D}{query}");
        page.StatusCode.Should().Be(listCode);
        detail.StatusCode.Should().Be(detailCode);
        page.Headers.CacheControl?.NoStore.Should().BeTrue();
        detail.Headers.CacheControl?.NoStore.Should().BeTrue();
        var listJson = await page.Content.ReadAsStringAsync();
        var itemJson = await detail.Content.ReadAsStringAsync();
        (listJson + itemJson).Should().NotContain("private");
        if (mode == "override") stub.Calls.Should().BeEmpty();
        if (mode != "ok") return;
        using var json = JsonDocument.Parse(listJson);
        var data = json.RootElement.GetProperty("data");
        data.GetProperty("employeeId").GetGuid().Should().Be(Self);
        data.GetProperty("items")[0].GetProperty("status").GetString().Should().Be("AtRisk");
        data.GetProperty("totalCount").GetInt32().Should().Be(21);
        itemJson.Should().Contain("Follow up").And.Contain("Real goal");
    }

    [Theory]
    [InlineData("ok", HttpStatusCode.OK)]
    [InlineData("override", HttpStatusCode.Forbidden)]
    [InlineData("manager", HttpStatusCode.BadRequest)]
    [InlineData("retry", HttpStatusCode.BadRequest)]
    [InlineData("foreignGoal", HttpStatusCode.Forbidden)]
    [InlineData("foreign", HttpStatusCode.BadGateway)]
    public async Task Standard_check_in_uses_canonical_goal_and_verifies_receipt(string mode, HttpStatusCode expected)
    {
        var stub = new Stub(mode);
        using var client = Create(stub);
        if (mode == "retry") client.DefaultRequestHeaders.Add("Idempotency-Key", "key");
        var input = new Dictionary<string, object> {
            ["employeeId"] = mode == "override" ? Guid.NewGuid() : Self,
            ["employeeName"] = "private", ["employeeCode"] = "private",
            ["status"] = "AtRisk", ["checkInType"] = "Standard", ["subject"] = "Check-in",
            ["summary"] = "Progress", ["employeeUpdate"] = "Progress",
            ["wins"] = Array.Empty<string>(), ["blockers"] = Array.Empty<string>(),
            ["relatedGoals"] = new[] { new { goalId = Goal, goalTitle = "private" } }
        };
        if (mode == "manager") input["managerEmployeeId"] = Guid.NewGuid();
        using var result = await client.PostAsJsonAsync(Route, input);
        result.StatusCode.Should().Be(expected);
        result.Headers.CacheControl?.NoStore.Should().BeTrue();
        stub.Calls.Count(x => x == Upstream).Should().Be(mode is "ok" or "foreign" ? 1 : 0);
        var raw = await result.Content.ReadAsStringAsync();
        raw.Should().NotContain("private");
        if (mode == "ok") raw.Should().Contain(Entry.ToString()).And.Contain(Self.ToString());
    }

    private HttpClient Create(Stub stub)
    {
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

    private sealed class Stub(string mode) : HttpMessageHandler, IHttpClientFactory
    {
        public List<string> Calls { get; } = [];
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("http://downstream.test/") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            Calls.Add(path);
            request.Headers.Authorization.Should().NotBeNull();
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            var row = new {
                id = Entry, employeeId = mode == "foreign" ? Guid.NewGuid() : Self, employeeEmail = "private",
                companyId = mode == "company" ? Guid.NewGuid() : Company, tenantId = mode == "tenant" ? "other" : "tenant-m",
                checkInDate = "2026-01-05T00:00:00", status = "atRisk", checkInType = 0, employeeUpdate = "Progress",
                relatedGoals = new[] { new { goalId = Goal, goalTitle = "Real goal" } },
                actionItems = new[] { new { description = "Follow up", assignedToEmail = "private" } }
            };
            object data;
            if (path == "/api/hr/employees/me" || path == $"/api/hr/employees/{Self:D}") data = new { id = Self };
            else if (path == $"{Upstream}/{Entry:D}") data = row;
            else if (path == $"/api/hr/performance/goals/employee/{Self:D}")
                data = new[] { new {
                    id = Goal, employeeId = mode == "foreignGoal" ? Guid.NewGuid() : Self, companyId = Company,
                    title = "Real goal", goalType = "individual", status = "active",
                    targetValue = 10, currentValue = 1, progressPercentage = 10
                } };
            else if (path == Upstream || path == Upstream + "/page")
            {
                request.Method.Should().Be(HttpMethod.Post);
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var body = json.RootElement;
                body.GetProperty("employeeId").GetGuid().Should().Be(Self);
                if (path == Upstream)
                {
                    body.GetRawText().Should().NotContain("private").And.Contain("Real goal");
                    data = row;
                }
                else
                {
                    body.EnumerateObject().Count().Should().Be(3);
                    body.GetProperty("pageNumber").GetInt32().Should().Be(2);
                    body.GetProperty("pageSize").GetInt32().Should().Be(20);
                    data = new { items = new[] { row }, totalCount = 21, pageNumber = 2, pageSize = 20 };
                }
            }
            else throw new InvalidOperationException("Unexpected endpoint.");
            return new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(JsonSerializer.Serialize(new { isSuccess = true, data }), Encoding.UTF8, "application/json")
            };
        }
    }
}

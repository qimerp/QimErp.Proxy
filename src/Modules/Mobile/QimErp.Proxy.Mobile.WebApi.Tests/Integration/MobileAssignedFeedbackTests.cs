using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public sealed class MobileAssignedFeedbackTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    private const string Route = "/api/mobile/performance/feedback-assignments";
    private static readonly Guid Company = Guid.NewGuid(), Self = Guid.NewGuid(), Subject = Guid.NewGuid(),
        Assignment = Guid.NewGuid(), Topic = Guid.NewGuid(), Criterion = Guid.NewGuid(), Other = Guid.NewGuid();

    private HttpClient Create(Stub stub)
    {
        var client = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(stub);
        })).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: "list", companyIds: Company.ToString(), defaultCompanyId: Company.ToString());
        return client;
    }

    [Fact]
    public async Task Only_my_invitation_is_projected_and_verified_once_by_fresh_read()
    {
        var stub = new Stub();
        using var client = Create(stub);
        using var page = await client.GetAsync(Route);
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        page.Headers.CacheControl?.NoStore.Should().BeTrue();
        var raw = await page.Content.ReadAsStringAsync();
        raw.Should().NotContain("private").And.NotContain(Other.ToString()).And.NotContain(Self.ToString());
        var assignments = JsonSerializer.Deserialize<JsonElement>(raw).GetProperty("data").GetProperty("assignments");
        assignments.GetArrayLength().Should().Be(1);
        var body = new { id = Assignment, version = assignments[0].GetProperty("version").GetString(),
            ratings = new[] { new { behaviourId = Topic, rating = 3, comment = "Clear" } } };
        using var sent = await client.PostAsJsonAsync(Route + "/ratings", body);
        sent.StatusCode.Should().Be(HttpStatusCode.OK);
        (await sent.Content.ReadAsStringAsync()).Should().Contain("\"confirmed\":true").And.NotContain("private");
        stub.Fresh.Should().BeTrue();
        using var retry = await client.PostAsJsonAsync(Route + "/ratings", body);
        retry.IsSuccessStatusCode.Should().BeFalse();
        stub.Writes.Should().Be(1);
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("foreign")]
    [InlineData("topic")]
    [InlineData("retry")]
    public async Task Invalid_or_stale_feedback_never_reaches_writer(string mode)
    {
        var stub = new Stub();
        using var client = Create(stub);
        var result = await client.GetFromJsonAsync<JsonElement>(Route);
        var version = result.GetProperty("data").GetProperty("assignments")[0].GetProperty("version").GetString();
        stub.Mode = mode;
        if (mode == "retry") client.DefaultRequestHeaders.Add("Idempotency-Key","replay");
        using var response = await client.PostAsJsonAsync(Route + "/ratings", new {
            id = Assignment, version, ratings = new[] { new { behaviourId = mode == "topic" ? Other : Topic, rating = 3 } }
        });
        response.IsSuccessStatusCode.Should().BeFalse();
        stub.Writes.Should().Be(0);
    }

    private sealed class Stub : HttpMessageHandler, IHttpClientFactory
    {
        public int Writes { get; private set; }
        public bool Fresh { get; private set; }
        public string Mode { get; set; } = "";
        public HttpClient CreateClient(string name) => new(this, false) { BaseAddress = new Uri("http://downstream.test/") };
        private object Invitation(Guid id, Guid provider) => new {
            id, employeeId = Subject, employeeName = "Jordan", employeeEmail = "private",
            status = "Requested", awaitingRaterApproval = false, isAnonymous = false,
            questions = Array.Empty<object>(), deadline = Mode == "expired" ? "2001-01-01T00:00:00" : null,
            providers = new[] { new { employee = new { id = provider }, status = Writes == 0 ? "Requested" : "Completed" } },
            competencyRatings = new object[] {
                new { providerEmployeeId = Other, rating = 5, comment = "private" }
            }.Concat(Writes == 0 ? Array.Empty<object>() : new object[] {
                new { providerEmployeeId = Self, competencyId = Criterion, rating = 3, comment = "Clear" }
            }).ToArray()
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            request.Headers.GetValues("X-Company-Id").Single().Should().Be(Company.ToString());
            request.Headers.Authorization.Should().NotBeNull();
            object data;
            if (path == "/api/hr/employees/me" || path == $"/api/hr/employees/{Self:D}") data = new { id = Self };
            else if (path == "/api/hr/performance/feedback-360/page")
                data = new { totalCount = 2, items = new[] { Invitation(Assignment, Self), Invitation(Other, Other) } };
            else if (path == "/api/hr/performance/behaviours/page")
                data = new { totalCount = 1, items = new[] { new { id = Topic, name = "Communication", isActive = true } } };
            else if (path == "/api/hr/performance/competencies/page")
                data = new { totalCount = 1, items = new[] { new { id = Criterion, name = "Listening", behaviourId = Topic } } };
            else if (path == $"/api/hr/performance/feedback-360/{Assignment:D}")
            {
                Fresh = Writes == 1;
                data = Invitation(Assignment, Mode == "foreign" ? Other : Self);
            }
            else if (path == $"/api/hr/performance/feedback-360/{Assignment:D}/competency-ratings/batch")
            {
                Writes++;
                request.Headers.Contains("Idempotency-Key").Should().BeFalse();
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                body.GetProperty("providerEmployeeId").GetGuid().Should().Be(Self);
                body.GetProperty("ratings")[0].GetProperty("competencyId").GetGuid().Should().Be(Criterion);
                data = Invitation(Assignment, Self);
            }
            else throw new InvalidOperationException("Unexpected endpoint.");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { isSuccess = true, data }) };
        }
    }
}

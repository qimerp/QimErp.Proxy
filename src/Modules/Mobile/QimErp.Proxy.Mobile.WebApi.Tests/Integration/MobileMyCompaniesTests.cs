using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using QimErp.Proxy.Mobile.Shared.Clients;

namespace QimErp.Proxy.Mobile.WebApi.Tests.Integration;

public sealed class MobileMyCompaniesTests(MobileInMemoryWebAppFactory factory)
    : IClassFixture<MobileInMemoryWebAppFactory>
{
    private static readonly Guid First = Guid.NewGuid(), Second = Guid.NewGuid(), Outside = Guid.NewGuid();
    private const string Route = "/api/mobile/companies/me";

    [Theory]
    [InlineData("list", "selected", 2)]
    [InlineData("all", "default", 1)]
    [InlineData("all", "all", 3)]
    public async Task Company_picker_intersects_current_claims_and_platform_membership(string scope, string mode, int count)
    {
        var stub = new Stub(mode);
        using var client = Client(stub, scope);
        using var response = await client.GetAsync(Route);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        var text = await response.Content.ReadAsStringAsync();
        text.Should().NotContain("private");
        var data = JsonSerializer.Deserialize<JsonElement>(text).GetProperty("data");
        var rows = data.GetProperty("companies");
        rows.GetArrayLength().Should().Be(count);
        foreach (var row in rows.EnumerateArray())
            row.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(new[] { "id", "name" });
        if (scope == "list")
        {
            text.Should().NotContain(Outside.ToString()).And.NotContain("Other");
            data.GetProperty("defaultCompanyId").ValueKind.Should().Be(JsonValueKind.Null);
            rows[1].GetProperty("id").GetGuid().Should().Be(Second);
        }
        else data.GetProperty("defaultCompanyId").GetGuid().Should().Be(First);
        stub.Calls.Should().Be(1);
    }

    [Theory]
    [InlineData("anonymous", 401, 0)]
    [InlineData("missing", 403, 0)]
    [InlineData("foreign", 403, 0)]
    [InlineData("query", 400, 0)]
    [InlineData("tenant", 502, 1)]
    [InlineData("outage", 502, 1)]
    public async Task Denies_invalid_scope_and_never_falls_back_to_all_companies(string mode, int status, int calls)
    {
        var stub = new Stub(mode);
        using var client = Client(stub, mode == "missing" ? null : "list");
        if (mode == "anonymous") client.DefaultRequestHeaders.Authorization = null;
        if (mode == "foreign") client.DefaultRequestHeaders.Add("X-Company-Id", Outside.ToString());
        using var response = await client.GetAsync(Route + (mode == "query" ? "?scope=all" : ""));
        ((int)response.StatusCode).Should().Be(status);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("private").And.NotContain("Other");
        stub.Calls.Should().Be(calls);
    }

    private HttpClient Client(Stub stub, string? scope)
    {
        var client = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(stub);
        })).CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Authorization = MobileTestAuth.Bearer(
            companyScope: scope, companyIds: scope == "list" ? $"{First},{Second}" : null);
        return client;
    }

    private sealed class Stub(string mode) : HttpMessageHandler, IHttpClientFactory
    {
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name)
        {
            name.Should().Be(DownstreamClientNames.Platform);
            return new HttpClient(this, false) { BaseAddress = new Uri("https://platform.test/") };
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            request.Method.Should().Be(HttpMethod.Get);
            request.RequestUri!.PathAndQuery.Should().Be("/api/companies/me");
            request.Headers.Authorization!.Scheme.Should().Be("Bearer");
            request.Headers.CacheControl?.NoStore.Should().BeTrue();
            if (mode == "outage") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                { Content = new StringContent("private") });
            object Row(Guid id, string name) => new { id, name, logo = "private", code = "private",
                tenantId = mode == "tenant" ? "another" : "tenant-m" };
            var data = new
            {
                multiCompanyEnabled = true,
                accessMode = mode == "default" ? "Default" : mode == "all" ? "All" : "Selected",
                defaultCompanyId = mode == "selected" ? Outside : First,
                companies = new[] { Row(First, "One"), Row(Second, "Two"), Row(Outside, "Other") }
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new { data }) });
        }
    }
}
